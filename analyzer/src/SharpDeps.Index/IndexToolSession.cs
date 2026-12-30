namespace SharpDeps.Index;

public sealed class IndexToolSession(string indexPath, string? overlayPath = null) : IDisposable
{
    private readonly Lock gate = new();
    private Slot? idle;
    private bool disposed;
    private long lastRead;
    internal long LastReadTick => Volatile.Read(ref lastRead);

    public string Query(string root, string tool, JsonElement arguments, bool json = false,
        CancellationToken token = default)
        => Query(root, tool, new QueryRequest(arguments), json, token);

    internal string Query(string root, string tool, QueryRequest request, bool json, CancellationToken token, bool warmup = false)
    {
        if (!warmup) Volatile.Write(ref lastRead, Environment.TickCount64);
        return Access(request.Workspace, token,
            (reader, cache) => new GraphQuery(reader, IndexPaths.Absolute(root), request, token, cache).Run(tool, json));
    }

    internal string? Prepare(Guid workspace, CancellationToken token, bool warmup = false)
        => Access(workspace, token, (reader, cache) =>
        {
            cache.PrepareImpact(reader, token);
            if (!warmup || reader.HasOverlay) return null;
            var sid = cache.Adjacency(reader, token).ImpactSample();
            if (sid != 0)
            {
                using var name = reader.Command("""
                    SELECT full_name FROM exact_catalog WHERE sid=$sid
                    AND length(full_name) BETWEEN 1 AND 1024 AND instr(full_name,'/')=0
                    """, ("$sid", sid));
                if (name.ExecuteScalar() is string symbol) return symbol;
            }
            using var sample = reader.Command("""
                SELECT full_name FROM exact_catalog
                WHERE full_name IS NOT NULL AND length(full_name) BETWEEN 1 AND 1024 AND instr(full_name,'/')=0 LIMIT 1
                """);
            return sample.ExecuteScalar() as string;
        });

    internal T Access<T>(Guid workspace, CancellationToken token, Func<IndexReader, GraphQuery.Cache, T> action)
    {
        token.ThrowIfCancellationRequested();
        var path = IndexPaths.Absolute(indexPath);
        IndexPaths.ExistingAttributes(path + "-wal");
        IndexPaths.ExistingAttributes(path + "-shm");
        var overlay = overlayPath == null ? null : IndexPaths.Absolute(overlayPath);
        if (overlay != null)
        {
            if (!File.Exists(overlay)) overlay = null;
            else
            {
                IndexPaths.ExistingAttributes(overlay + "-wal");
                IndexPaths.ExistingAttributes(overlay + "-shm");
            }
        }
        Slot? slot;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            slot = idle;
            idle = null;
        }
        try
        {
            if (slot != null && !slot.Current(path, overlay))
            {
                slot.Connection.Dispose();
                slot = null;
            }
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var opening = slot == null;
                if (slot == null)
                {
                    IndexDatabase.InspectHeader(path);
                    slot = new Slot(IndexDatabase.Open(path, SqliteOpenMode.ReadOnly), overlay);
                }
                if (!slot.TryRead(path, workspace, action, out var result))
                {
                    slot.Connection.Dispose();
                    slot = null;
                    continue;
                }
                lock (gate)
                {
                    if (!disposed && idle == null && (!opening || slot.Current(path, overlay)))
                    {
                        idle = slot;
                        slot = null;
                    }
                }
                return result;
            }
        }
        finally { slot?.Connection.Dispose(); }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            idle?.Connection.Dispose();
            idle = null;
        }
    }

    private sealed class Slot(SqliteConnection connection, string? overlay)
    {
        internal readonly SqliteConnection Connection = connection;
        private (long Main, long Delta, long Epoch) version;
        private GraphQuery.Cache? cache;

        internal bool Current(string path, string? candidate) =>
            overlay == candidate && IsCurrent(Connection, "main", path) &&
            (overlay == null || IsCurrent(Connection, "delta", overlay));

        internal bool TryRead<T>(string path, Guid workspace, Func<IndexReader, GraphQuery.Cache, T> action, out T result)
        {
            using var transaction = Connection.BeginTransaction(deferred: true);
            var opening = cache == null;
            IndexDatabase.CheckIdentity(Connection, transaction, HarnessIdentity.WorkspaceId(workspace));
            var reader = new IndexReader(Connection, transaction, path, attached: overlay != null && cache != null);
            if (cache == null)
            {
                IndexDatabase.CheckCatalog(Connection, transaction);
                if (overlay != null)
                {
                    reader.AttachOverlay(overlay);
                    if (!reader.HasOverlay) throw IndexReader.BaseChanged();
                }
            }
            var current = (Version("PRAGMA main.data_version"), overlay == null ? 0 : Version("PRAGMA delta.data_version"), reader.Generation);
            if (cache == null || current != version)
            {
                if (cache != null && overlay != null)
                {
                    result = default!;
                    return false;
                }
                if (cache != null) IndexDatabase.CheckCatalog(Connection, transaction);
                cache = new GraphQuery.Cache { PreviousGraph = reader.Generation > version.Epoch ? cache?.Graph ?? cache?.PreviousGraph : null };
                version = current;
            }
            result = action(reader, cache);
            if (opening && overlay != null) transaction.Commit();
            return true;

            long Version(string pragma) => (long)IndexDatabase.Scalar(Connection, transaction, pragma)!;
        }
    }

    private const int HasMoved = 20;
    private const int Win32GetHandle = 29;
    private const int FileIdInfo = 18;

    private static bool IsCurrent(SqliteConnection connection, string name, string path)
    {
        var nativeFile = IntPtr.Zero;
        var database = connection.Handle!.DangerousGetHandle();
        if (!OperatingSystem.IsWindows())
            return sqlite3_file_control(database, name, HasMoved, ref nativeFile) == 0 && nativeFile == IntPtr.Zero;

        if (sqlite3_file_control(database, name, Win32GetHandle, ref nativeFile) != 0
            || nativeFile == IntPtr.Zero || nativeFile == new IntPtr(-1)
            || !GetFileInformationByHandleEx(nativeFile, FileIdInfo, out var stored, 24))
            return false;
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return GetFileInformationByHandleEx(file.DangerousGetHandle(), FileIdInfo, out var current, 24) && current == stored;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FileIdentity(ulong Volume, ulong Low, ulong High);

    [DllImport("e_sqlite3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_file_control(IntPtr database,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string databaseName, int operation, ref IntPtr value);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(IntPtr handle, int informationClass,
        out FileIdentity information, uint bufferSize);
}
