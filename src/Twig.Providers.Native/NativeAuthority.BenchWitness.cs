using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using SQLitePCL;
using Twig.Core;

namespace Twig.Providers.Native;

public sealed partial class NativeAuthority
{
    internal async Task<Result<BenchReadWitness>> OpenBenchReadWitnessAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return Result<BenchReadWitness>.Fail(ErrorCode.Unsupported, "Native Bench file continuity is not supported on this platform.");
        return await NativeGuard.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var file = OpenNamedFile();
            SqliteConnection? db = null;
            try
            {
                var identity = ReadFileIdentity(file);
                var readOnly = new SqliteConnectionStringBuilder(connectionString)
                { Mode = SqliteOpenMode.ReadOnly, DefaultTimeout = 1 };
                db = new(readOnly.ToString());
                await db.OpenAsync(ct);
                var version = await ReadBenchVersionAsync(db, identity, ct);
                return new BenchReadWitness(this, db, file, identity, version);
            }
            catch
            {
                if (db is not null) await db.DisposeAsync();
                file.Dispose();
                throw;
            }
        });
    }

    internal sealed class BenchReadWitness(NativeAuthority authority, SqliteConnection db, FileStream file,
        BenchFileIdentity identity, long version) : IDisposable
    {
        private FileStream? heldFile = file;
        internal BenchFileIdentity Identity => identity;
        internal FileStream DetachNamedFile() => Interlocked.Exchange(ref heldFile, null)
            ?? throw new InvalidOperationException("The native identity handle has already been detached.");
        internal Task<Result<bool>> CheckAsync(CancellationToken ct) => NativeGuard.Run(async () =>
        {
            if (await authority.ReadBenchVersionAsync(db, identity, ct) != version)
                throw new NativeFailure(ErrorCode.Conflict, "The native authority changed during the issuer check.");
            return true;
        });

        internal Task<Result<ImmutableArray<WorkItem>>> CaptureItemsAsync(int maximumItems, CancellationToken ct) =>
            NativeGuard.Run(async () =>
            {
                ct.ThrowIfCancellationRequested();
                if (maximumItems <= 0 || maximumItems == int.MaxValue)
                    throw new NativeFailure(ErrorCode.InvalidInput, "A bounded native item capture is required.");
                RequireActualBenchFile(db, identity);
                using var transaction = db.BeginTransaction(deferred: true);
                if (await authority.ReadBenchVersionAsync(db, transaction, identity, ct) != version)
                    throw new NativeFailure(ErrorCode.Conflict, "The native authority changed before membership capture.");
                var items = await authority.ReadItemsAsync(db, transaction, maximumItems + 1, ct);
                if (items.Length > maximumItems)
                    throw new NativeFailure(ErrorCode.Partial, "The native authority exceeds the Bench capture bound.");
                return items;
            });

        public void Dispose()
        {
            db.Dispose();
            heldFile?.Dispose();
        }
    }

    private async Task<long> ReadBenchVersionAsync(SqliteConnection db, BenchFileIdentity identity, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RequireActualBenchFile(db, identity);
        using var transaction = db.BeginTransaction(deferred: true);
        return await ReadBenchVersionAsync(db, transaction, identity, ct);
    }

    private async Task<long> ReadBenchVersionAsync(SqliteConnection db, SqliteTransaction transaction, BenchFileIdentity identity,
        CancellationToken ct)
    {
        await CheckIdentity(db, transaction, ct);
        await using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA data_version;";
        if (await command.ExecuteScalarAsync(ct) is not long version || version <= 0)
            throw new NativeFailure(ErrorCode.Unavailable, "The native store did not supply comparison evidence.");
        using var current = OpenNamedFile();
        if (ReadFileIdentity(current) != identity)
            throw new NativeFailure(ErrorCode.Conflict, "The admitted native authority file changed.");
        return version;
    }

    internal static void RequireActualBenchFile(SqliteConnection db, BenchFileIdentity expected)
    {
        const int win32GetHandle = 29;
        if (!OperatingSystem.IsWindows() || raw.GetNativeLibraryName() != "e_sqlite3" || db.Handle is not { } sqlite)
            throw new NativeFailure(ErrorCode.Unsupported, "The native SQLite connection cannot prove its physical file identity.");
        var acquired = false;
        try
        {
            sqlite.DangerousAddRef(ref acquired);
            if (SqliteFileControl(sqlite.DangerousGetHandle(), "main", win32GetHandle, out var actual) != raw.SQLITE_OK
                || actual == IntPtr.Zero || actual == new IntPtr(-1))
                throw new NativeFailure(ErrorCode.Unsupported, "The SQLite VFS did not provide its main database file handle.");
            using var borrowed = new SafeFileHandle(actual, ownsHandle: false);
            if (ReadFileIdentity(borrowed) != expected)
                throw new NativeFailure(ErrorCode.Conflict, "SQLite did not open the admitted native authority file.");
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new NativeFailure(ErrorCode.Unsupported, "The bundled SQLite file-control operation is unavailable.");
        }
        finally
        {
            if (acquired) sqlite.DangerousRelease();
        }
    }

    private FileStream OpenNamedFile() =>
        new(DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    internal static BenchFileIdentity ReadFileIdentity(FileStream file) => ReadFileIdentity(file.SafeFileHandle);

    private static BenchFileIdentity ReadFileIdentity(SafeFileHandle file)
    {
        const int fileIdInfo = 18;
        if (!GetFileInformationByHandleEx(file, fileIdInfo, out var identity, 24)
            || identity is { Low: 0, High: 0 })
            throw new NativeFailure(ErrorCode.Unavailable, "The native authority has no supported file identity.");
        return identity;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct BenchFileIdentity(ulong Volume, ulong Low, ulong High);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass,
        out BenchFileIdentity identity, uint size);

    [LibraryImport("e_sqlite3", EntryPoint = "sqlite3_file_control", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static partial int SqliteFileControl(IntPtr db, string schema, int operation, out IntPtr argument);
}
