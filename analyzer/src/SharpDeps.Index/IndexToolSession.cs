namespace SharpDeps.Index;

using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SharpDeps.Analysis.Core.Identity;

public sealed class IndexToolSession(string indexPath) : IDisposable
{
    private readonly Lock gate = new();
    private Slot? idle;
    private bool disposed;

    public string Query(string root, string tool, JsonElement arguments, bool json = false,
        CancellationToken token = default)
        => Query(root, tool, new QueryRequest(arguments), json, token);

    internal string Query(string root, string tool, QueryRequest request, bool json, CancellationToken token)
        => Access(request.Workspace, token,
            (reader, cache) => new GraphQuery(reader, IndexPaths.Absolute(root), request, token, cache).Run(tool, json));

    internal void Prepare(Guid workspace, CancellationToken token)
        => Access(workspace, token, (reader, cache) => cache.PrepareImpact(reader, token));

    private T Access<T>(Guid workspace, CancellationToken token, Func<IndexReader, GraphQuery.Cache, T> action)
    {
        token.ThrowIfCancellationRequested();
        var path = IndexPaths.Absolute(indexPath);
        IndexPaths.ExistingAttributes(path + "-wal");
        IndexPaths.ExistingAttributes(path + "-shm");
        Slot? slot;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            slot = idle;
            idle = null;
        }
        try
        {
            if (slot != null && !IsCurrent(slot.Connection, path))
            {
                slot.Connection.Dispose();
                slot = null;
            }
            var opening = slot == null;
            if (slot == null)
            {
                IndexDatabase.InspectHeader(path);
                slot = new Slot(IndexDatabase.Open(path, SqliteOpenMode.ReadOnly));
            }
            T result;
            using (var transaction = slot.Connection.BeginTransaction(deferred: true))
            {
                IndexDatabase.CheckIdentity(slot.Connection, transaction, HarnessIdentity.WorkspaceId(workspace));
                var reader = new IndexReader(slot.Connection, transaction, path);
                result = action(reader, slot.GetCache(reader, transaction));
            }
            lock (gate)
            {
                if (!disposed && idle == null && (!opening || IsCurrent(slot.Connection,path)))
                {
                    idle = slot;
                    slot = null;
                }
            }
            return result;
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

    private sealed class Slot(SqliteConnection connection)
    {
        internal readonly SqliteConnection Connection = connection;
        private (long Version, long Epoch) version;
        private GraphQuery.Cache? cache;

        internal GraphQuery.Cache GetCache(IndexReader reader, SqliteTransaction transaction)
        {
            using var command = reader.Command("PRAGMA data_version");
            var current = ((long)command.ExecuteScalar()!, reader.Generation);
            if (cache == null || current != version)
            {
                IndexDatabase.CheckCatalog(Connection, transaction);
                cache = new GraphQuery.Cache { PreviousGraph = reader.Generation > version.Epoch ? cache?.Graph ?? cache?.PreviousGraph : null };
                version = current;
            }
            return cache;
        }
    }

    private const int HasMoved = 20;
    private const int Win32GetHandle = 29;
    private const int FileIdInfo = 18;

    private static bool IsCurrent(SqliteConnection connection, string path)
    {
        var nativeFile = IntPtr.Zero;
        var database = connection.Handle!.DangerousGetHandle();
        if (!OperatingSystem.IsWindows())
            return sqlite3_file_control(database, "main", HasMoved, ref nativeFile) == 0 && nativeFile == IntPtr.Zero;

        if (sqlite3_file_control(database, "main", Win32GetHandle, ref nativeFile) != 0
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
