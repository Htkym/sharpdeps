namespace SharpDeps.Mcp;

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using SharpDeps.Cli;
using SharpDeps.Index;

internal sealed class WarmGraphQuery : IDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint ReadAttributes = 0x80;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint Overlapped = 0x40000000;
    private const int FileIdInfo = 18;
    private const int FileAttributeTagInfo = 9;
    private const int WalIndexBlockSize = 32768;

    internal Action? DuringGuardedRead { get; set; }
    private readonly object gate = new();
    private sealed record Answer(JsonElement Json, long? Epoch, int Size);
    private readonly Dictionary<(string Operation, string Input), Answer> entries = [];
    private long epoch;
    private Guard? main, wal, shm;
    private byte[]? workspace;
    private int retainedChars;
    private int requested;
    private bool lookedUpName;
    private bool catalogAttempted;
    private bool retriedCatalog;
    private int deferCatalog;
    private IndexReader.ExactNameCatalog? catalog;

    internal JsonElement Query(string path, string root, string operation, JsonElement input,
        Func<JsonElement> read, CancellationToken token)
    {
        if (Interlocked.Exchange(ref requested, 1) == 0 || !Monitor.TryEnter(gate)) return read();
        try
        {
            using var files = Files.Open(path, root);
            if (files is null) { Clear(); return read(); }
            var state = files.State.Bytes(4096);
            if (state is null) { Clear(); return read(); }
            state = SHA256.HashData(state);
            var key = (operation, input.GetRawText());
            if (workspace is null || !state.AsSpan().SequenceEqual(workspace) || !files.Main.Matches(main) || !files.Wal.Matches(wal) || !files.Shm.Matches(shm))
            {
                Clear();
                workspace = state;
                main = Guard.TryCreate(files.Main);
                wal = Guard.TryCreate(files.Wal);
                shm = Guard.TryCreate(files.Shm);
            }
            if (!Valid()) { Clear(); return read(); }
            entries.TryGetValue(key, out var saved);
            if (saved?.Epoch == epoch) return saved.Json;

            var wantsNames = operation == "lookup" && IsNameLookup(input);
            if (wantsNames && catalog is not null && catalog.TryQueryExactNames(input, out var coordinate, token))
                return coordinate;
            if (saved is not null)
            {
                // Recompute only a previously requested ordinary SQL answer under the newly guarded checkpoint.
                var checkedAnswer = Guarded(reader => (JsonElement?)reader.QueryGraph(operation, input, root, false, token), token);
                if (checkedAnswer is { } current && JsonElement.DeepEquals(current, saved.Json))
                {
                    entries[key] = saved with { Epoch = epoch };
                    return current;
                }
            }

            if (wantsNames && deferCatalog > 0) deferCatalog--;
            var loadCatalog = wantsNames && lookedUpName && !catalogAttempted && deferCatalog == 0 &&
                (!input.TryGetProperty("maxMilliseconds", out var budget) || budget.GetInt32() >= 1000);
            lookedUpName |= wantsNames;
            var before = files.Shm.CheckpointedWalIndex();
            JsonElement result;
            try { result = read(); }
            catch { Clear(); throw; }

            // SQLite byte-range locks can break the main-file oplock when its locking page lies within the database.
            var cacheResult = main!.Intact;
            if (!cacheResult)
            {
                main.Dispose();
                main = Guard.TryCreate(files.Main);
                epoch++;
                if (catalog is not null) catalogAttempted = false;
                catalog = null;
            }
            shm!.Dispose();
            shm = Guard.TryCreate(files.Shm);
            if (!Valid() || before is null || !before.AsSpan().SequenceEqual(files.Shm.CheckpointedWalIndex()))
            { Clear(); return result; }

            if (loadCatalog && HasUniqueCoordinates(result))
            {
                using var allowance = CancellationTokenSource.CreateLinkedTokenSource(token);
                allowance.CancelAfter(TimeSpan.FromMilliseconds(75));
                var loaded = Guarded(reader => reader.BuildExactNameCatalog(allowance.Token), allowance.Token);
                if (!Valid()) { Clear(); return result; }
                catalogAttempted = loaded is not null || !allowance.IsCancellationRequested || retriedCatalog;
                if (!catalogAttempted) { retriedCatalog = true; deferCatalog = 8; }
                if (loaded is not null && loaded.TryQueryExactNames(input, out var check, token) && JsonElement.DeepEquals(check, result))
                    catalog = loaded;
            }
            var size = key.Item1.Length + key.Item2.Length + result.GetRawText().Length;
            const int maximumChars = 256 * 1024;
            if (size <= maximumChars / 4)
            {
                if (entries.Remove(key, out var previous)) retainedChars -= previous.Size;
                if (entries.Count >= 64 || retainedChars + size > maximumChars) { entries.Clear(); retainedChars = 0; }
                entries.Add(key, new(result, cacheResult ? epoch : null, size));
                retainedChars += size;
            }
            return result;

            T? Guarded<T>(Func<IndexReader, T?> query, CancellationToken limit)
            {
                if (!Valid() || !files.Main.WalMode() || files.Shm.CheckpointedWalIndex() is null || File.Exists(path + "-journal"))
                    return default;
                try
                {
                    var uuid = CliWorkspaceState.Open(root, create: false).WorkspaceUuid;
                    var value = IndexReader.ReadGuardedCheckpointed(path, uuid, reader =>
                    {
                        DuringGuardedRead?.Invoke();
                        return query(reader);
                    }, limit);
                    return Valid() && !File.Exists(path + "-journal") ? value : default;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    token.ThrowIfCancellationRequested();
                    return default;
                }
            }
        }
        finally { Monitor.Exit(gate); }
    }

    private static bool HasUniqueCoordinates(JsonElement answer) => answer.TryGetProperty("at", out var at) &&
        (at.ValueKind == JsonValueKind.String || at.ValueKind == JsonValueKind.Array &&
            at.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String));

    private static bool IsNameLookup(JsonElement input)
    {
        if (input.TryGetProperty("queries", out _)) return true;
        if (!input.TryGetProperty("query", out var query) || query.ValueKind != JsonValueKind.String) return false;
        return Path.GetExtension(query.GetString()!).ToLowerInvariant() is not (".md" or ".mdx" or ".markdown");
    }

    private bool Valid() => main?.Intact == true && wal?.Intact == true && shm?.Intact == true;

    private void Clear()
    {
        catalog = null;
        catalogAttempted = false;
        lookedUpName = false;
        retriedCatalog = false;
        deferCatalog = 0;
        workspace = null;
        main?.Dispose(); main = null;
        wal?.Dispose(); wal = null;
        shm?.Dispose(); shm = null;
        entries.Clear();
        retainedChars = 0;
        epoch = 0;
    }

    public void Dispose() { lock (gate) Clear(); }

    private sealed record Files(FileView Main, FileView Wal, FileView Shm, FileView State) : IDisposable
    {
        public static Files? Open(string path, string root)
        {
            FileView? main = null, wal = null, shm = null, state = null;
            try
            {
                var configDir = Path.Combine(root, ".sharpdeps");
                if ((File.GetAttributes(configDir) & FileAttributes.ReparsePoint) != 0) return null;
                state = FileView.Open(Path.Combine(configDir, "workspace.json"), FileShare.Read);
                if (File.Exists(path + "-journal")) return null;
                main = FileView.Open(path);
                wal = FileView.Open(path + "-wal");
                if (RandomAccess.GetLength(wal.Handle) != 0) return null;
                shm = FileView.Open(path + "-shm");
                var length = RandomAccess.GetLength(shm.Handle);
                if (length < WalIndexBlockSize || length % WalIndexBlockSize != 0) return null;
                var files = new Files(main, wal, shm, state);
                main = wal = shm = state = null;
                return files;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
            finally { main?.Dispose(); wal?.Dispose(); shm?.Dispose(); state?.Dispose(); }
        }

        public void Dispose() { Main.Dispose(); Wal.Dispose(); Shm.Dispose(); State.Dispose(); }
    }

    private sealed record FileView(string Path, FileIdentity Id, SafeFileHandle Handle) : IDisposable
    {
        public static FileView Open(string path, FileShare share = FileShare.ReadWrite)
        {
            var handle = CreateFileW(path, GenericRead, (uint)share, 0, OpenExisting, OpenReparsePoint, 0);
            try
            {
                if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out FileTag tag, 8)
                    || (tag.Attributes & FileAttributes.ReparsePoint) != 0
                    || !GetFileInformationByHandleEx(handle, FileIdInfo, out FileIdentity id, 24) || (id.Low | id.High) == 0)
                    throw new IOException();
                return new(path, id, handle);
            }
            catch { handle.Dispose(); throw; }
        }

        internal bool Matches(Guard? guard) => guard?.Id == Id && guard.Intact;

        internal byte[]? Bytes(int maximum)
        {
            try
            {
                var length = RandomAccess.GetLength(Handle);
                if (length < 1 || length > maximum) return null;
                var bytes = new byte[(int)length];
                return RandomAccess.Read(Handle, bytes, 0) == bytes.Length ? bytes : null;
            }
            catch (IOException) { return null; }
        }

        internal bool WalMode()
        {
            Span<byte> format = stackalloc byte[2];
            try { return RandomAccess.Read(Handle, format, 18) == 2 && format[0] == 2 && format[1] == 2; }
            catch (IOException) { return false; }
        }

        internal byte[]? CheckpointedWalIndex()
        {
            const int headerSize = 48;
            var block = new byte[WalIndexBlockSize];
            try
            {
                if (RandomAccess.Read(Handle, block, 0) != block.Length) return null;
            }
            catch (IOException) { return null; }
            // With mxFrame=0 no hash block can select a WAL frame; SQLite duplicates its header for readers.
            var header = block.AsSpan(0, headerSize);
            return BinaryPrimitives.ReadUInt32LittleEndian(header) == 3007000 && header[12] == 1 &&
                BinaryPrimitives.ReadUInt32LittleEndian(header[16..]) == 0 &&
                header.SequenceEqual(block.AsSpan(headerSize, headerSize)) ? block : null;
        }

        public void Dispose() => Handle.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FileIdentity(ulong Volume, ulong Low, ulong High);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FileTag(FileAttributes Attributes, uint ReparseTag);

    private sealed class Guard : IDisposable
    {
        private const uint RequestOplock = 0x90240;
        private const int ErrorIoPending = 997;
        private const short InputSize = 12;
        private const int OutputSize = 24;
        private const int ReadAndHandleCaching = 3;
        private readonly SafeFileHandle file;
        private readonly EventWaitHandle signal = new(false, EventResetMode.ManualReset);
        private readonly nint overlapped;
        private readonly object lifetime = new();
        private RegisteredWaitHandle? onBreak;
        private bool pending;
        private bool disposed;
        public FileIdentity Id { get; }
        public bool Intact => pending && !signal.WaitOne(0);

        private Guard(SafeFileHandle file, FileIdentity id)
        {
            this.file = file;
            Id = id;
            var native = new OverlappedRequest { Event = signal.SafeWaitHandle.DangerousGetHandle() };
            overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<OverlappedRequest>() + InputSize + OutputSize);
            Marshal.StructureToPtr(native, overlapped, false);
            var input = overlapped + Marshal.SizeOf<OverlappedRequest>();
            Marshal.WriteInt16(input, 0, 1);
            Marshal.WriteInt16(input, 2, InputSize);
            Marshal.WriteInt32(input, 4, ReadAndHandleCaching);
            Marshal.WriteInt32(input, 8, 1);
        }

        internal static Guard? TryCreate(FileView source)
        {
            try
            {
                var handle = CreateFileW(source.Path, ReadAttributes, (uint)(FileShare.ReadWrite | FileShare.Delete),
                    0, OpenExisting, OpenReparsePoint | Overlapped, 0);
                if (!GetFileInformationByHandleEx(handle, FileIdInfo, out FileIdentity id, 24) || id != source.Id)
                { handle.Dispose(); return null; }

                var guard = new Guard(handle, id);
                var input = guard.overlapped + Marshal.SizeOf<OverlappedRequest>();
                if (!DeviceIoControl(handle, RequestOplock, input, InputSize, input + InputSize, OutputSize, 0, guard.overlapped)
                    && Marshal.GetLastPInvokeError() == ErrorIoPending)
                {
                    guard.pending = true;
                    guard.onBreak = ThreadPool.UnsafeRegisterWaitForSingleObject(guard.signal,
                        static (state, _) => ((Guard)state!).ReleaseBrokenHandle(), guard,
                        Timeout.Infinite, executeOnlyOnce: true);
                    return guard;
                }
                guard.Dispose();
                return null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        }

        private void ReleaseBrokenHandle()
        {
            // Closing acknowledges a read-handle break even when the MCP server receives no more requests.
            lock (lifetime) file.Dispose();
        }

        public void Dispose()
        {
            onBreak?.Unregister(null);
            lock (lifetime)
            {
                if (disposed) return;
                disposed = true;
                if (pending && !file.IsClosed)
                {
                    CancelIoEx(file, overlapped);
                    GetOverlappedResult(file, overlapped, out _, true);
                }
                pending = false;
                file.Dispose();
                Marshal.FreeHGlobal(overlapped);
                signal.Dispose();
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OverlappedRequest { public nint Internal, InternalHigh; public uint Offset, OffsetHigh; public nint Event; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int type, out FileIdentity id, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int type, out FileTag tag, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, nint input, int inputSize,
        nint output, int outputSize, nint returned, nint overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateFileW([MarshalAs(UnmanagedType.LPWStr)] string path, uint access,
        uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle file, nint overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(SafeFileHandle file, nint overlapped, out uint bytes, bool wait);
}
