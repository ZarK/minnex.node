using System.Runtime.InteropServices;
using System.Text;

namespace Tjalve.Minnex.Storage;

/// <summary>SQLite lock/busy error surfaced by <see cref="NativeSqlite"/>.</summary>
internal sealed class NativeSqliteBusyException : Exception
{
    public NativeSqliteBusyException(int errCode, string message) : base(message) => ErrCode = errCode;

    public int ErrCode { get; }
}

/// <summary>
/// Zero-dependency NativeAOT-compatible bindings to a bundled <c>e_sqlite3</c> (for example via
/// <c>Microsoft.Data.Sqlite</c> / <c>SQLitePCLRaw</c>) or POSIX system <c>libsqlite3</c> shared library
/// for default Phase A WAL checkpointing and <c>PRAGMA quick_check</c>.
/// Callers may also supply custom <c>CheckpointDatabase</c> / <c>VerifySqliteDatabase</c> delegates.
/// </summary>
internal static unsafe class NativeSqlite
{
    const int SqliteOk = 0;
    const int SqliteBusy = 5;
    const int SqliteLocked = 6;
    const int SqliteIoErr = 10;
    const int SqliteFull = 13;
    const int SqliteRow = 100;
    const int SqliteDone = 101;

    const int SqliteOpenReadOnly = 0x00000001;
    const int SqliteOpenReadWrite = 0x00000002;
    const int SqliteOpenCreate = 0x00000004;
    const int SqliteOpenUri = 0x00000040;

    sealed class Api
    {
        public delegate* unmanaged[Cdecl]<byte*, IntPtr*, int, byte*, int> OpenV2;
        public delegate* unmanaged[Cdecl]<IntPtr, int> Close;
        public delegate* unmanaged[Cdecl]<IntPtr, int, int> BusyTimeout;
        public delegate* unmanaged[Cdecl]<IntPtr, byte*, int, IntPtr*, IntPtr*, int> PrepareV2;
        public delegate* unmanaged[Cdecl]<IntPtr, int> Step;
        public delegate* unmanaged[Cdecl]<IntPtr, int, int> ColumnInt;
        public delegate* unmanaged[Cdecl]<IntPtr, int, byte*> ColumnText;
        public delegate* unmanaged[Cdecl]<IntPtr, int> FinalizeStmt;
        public delegate* unmanaged[Cdecl]<IntPtr, byte*> ErrMsg;
        public delegate* unmanaged[Cdecl]<IntPtr, int> ErrCode;
    }

    static readonly Lazy<Api?> LoadedApi = new(TryLoadApi, LazyThreadSafetyMode.ExecutionAndPublication);

    public static bool IsAvailable => LoadedApi.Value is not null;

    static Api RequireApi() =>
        LoadedApi.Value ?? throw new PlatformNotSupportedException(
            "No native SQLite library (e_sqlite3 / libsqlite3) could be loaded. "
            + "Bundle e_sqlite3 (Microsoft.Data.Sqlite / SQLitePCLRaw) or provide CheckpointDatabase / VerifySqliteDatabase delegates in the migration options.");

    static IEnumerable<string> BundledSqlitePaths(string fileName)
    {
        var baseDir = AppContext.BaseDirectory;
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            _ => "x64",
        };

        var rids = OperatingSystem.IsWindows()
            ? new[] { $"win-{arch}" }
            : OperatingSystem.IsMacOS()
                ? new[] { $"osx-{arch}" }
                : new[] { $"linux-{arch}", $"linux-musl-{arch}" };

        foreach (var rid in rids)
        {
            yield return Path.Combine(baseDir, "runtimes", rid, "native", fileName);
        }

        yield return Path.Combine(baseDir, fileName);
    }

    static Api? TryLoadApi()
    {
        var candidates = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            // Never P/Invoke system winsqlite3.dll or arbitrary PATH sqlite3.dll on Windows;
            // prefer bundled e_sqlite3.dll (or app-local sqlite3.dll).
            candidates.AddRange(BundledSqlitePaths("e_sqlite3.dll"));
            candidates.AddRange(BundledSqlitePaths("sqlite3.dll"));
            candidates.Add("e_sqlite3");
        }
        else if (OperatingSystem.IsMacOS())
        {
            candidates.AddRange(BundledSqlitePaths("libe_sqlite3.dylib"));
            candidates.Add("e_sqlite3");
            candidates.Add("/usr/lib/libsqlite3.dylib");
            candidates.Add("libsqlite3.dylib");
            candidates.Add("sqlite3");
        }
        else if (OperatingSystem.IsLinux())
        {
            candidates.AddRange(BundledSqlitePaths("libe_sqlite3.so"));
            candidates.Add("e_sqlite3");
            candidates.Add("libsqlite3.so.0");
            candidates.Add("libsqlite3.so");
            candidates.Add("sqlite3");
        }
        else
        {
            candidates.Add("e_sqlite3");
            candidates.Add("sqlite3");
        }

        foreach (var candidate in candidates)
        {
            IntPtr lib;
            if (Path.IsPathRooted(candidate))
            {
                if (!File.Exists(candidate) || !NativeLibrary.TryLoad(candidate, out lib)) continue;
            }
            else if (!NativeLibrary.TryLoad(candidate, typeof(NativeSqlite).Assembly, null, out lib))
            {
                continue;
            }

            if (TryBind(lib) is { } api) return api;
            NativeLibrary.Free(lib);
        }

        return null;
    }

    static Api? TryBind(IntPtr lib)
    {
        if (!NativeLibrary.TryGetExport(lib, "sqlite3_open_v2", out var openV2)
            || !NativeLibrary.TryGetExport(lib, "sqlite3_close", out var close)
            || !NativeLibrary.TryGetExport(lib, "sqlite3_busy_timeout", out var busyTimeout)
            || !NativeLibrary.TryGetExport(lib, "sqlite3_prepare_v2", out var prepareV2)
            || !NativeLibrary.TryGetExport(lib, "sqlite3_step", out var step)
            || !NativeLibrary.TryGetExport(lib, "sqlite3_column_int", out var columnInt)
            || !NativeLibrary.TryGetExport(lib, "sqlite3_column_text", out var columnText)
            || !NativeLibrary.TryGetExport(lib, "sqlite3_finalize", out var finalize)
            || !NativeLibrary.TryGetExport(lib, "sqlite3_errmsg", out var errmsg)
            || !NativeLibrary.TryGetExport(lib, "sqlite3_errcode", out var errcode))
        {
            return null;
        }

        // Explicitly initialize SQLite once inside Lazy<Api?> so SQLITE_OMIT_AUTOINIT builds
        // and concurrent multi-threaded callers never race on first open.
        if (NativeLibrary.TryGetExport(lib, "sqlite3_initialize", out var initPtr))
        {
            var initFn = (delegate* unmanaged[Cdecl]<int>)initPtr;
            if (initFn() != SqliteOk) return null;
        }

        return new Api
        {
            OpenV2 = (delegate* unmanaged[Cdecl]<byte*, IntPtr*, int, byte*, int>)openV2,
            Close = (delegate* unmanaged[Cdecl]<IntPtr, int>)close,
            BusyTimeout = (delegate* unmanaged[Cdecl]<IntPtr, int, int>)busyTimeout,
            PrepareV2 = (delegate* unmanaged[Cdecl]<IntPtr, byte*, int, IntPtr*, IntPtr*, int>)prepareV2,
            Step = (delegate* unmanaged[Cdecl]<IntPtr, int>)step,
            ColumnInt = (delegate* unmanaged[Cdecl]<IntPtr, int, int>)columnInt,
            ColumnText = (delegate* unmanaged[Cdecl]<IntPtr, int, byte*>)columnText,
            FinalizeStmt = (delegate* unmanaged[Cdecl]<IntPtr, int>)finalize,
            ErrMsg = (delegate* unmanaged[Cdecl]<IntPtr, byte*>)errmsg,
            ErrCode = (delegate* unmanaged[Cdecl]<IntPtr, int>)errcode,
        };
    }

    static byte[] ToUtf8Z(string text)
    {
        var count = Encoding.UTF8.GetByteCount(text);
        var buf = new byte[count + 1];
        Encoding.UTF8.GetBytes(text, 0, text.Length, buf, 0);
        buf[count] = 0;
        return buf;
    }

    static string GetErrorMessage(Api api, IntPtr db)
    {
        if (db == IntPtr.Zero) return "SQLite error";
        var ptr = api.ErrMsg(db);
        return ptr is null ? "SQLite error" : Marshal.PtrToStringUTF8((IntPtr)ptr) ?? "SQLite error";
    }

    static Exception MapSqliteError(Api api, IntPtr db, int rc, string context)
    {
        var primary = rc & 0xFF;
        var msg = $"{context}: {GetErrorMessage(api, db)} (rc={rc})";
        if (primary is SqliteBusy or SqliteLocked)
        {
            return new NativeSqliteBusyException(primary, msg);
        }

        if (primary == SqliteFull)
        {
            return new IOException($"ENOSPC: {msg}", unchecked((int)0x8007001Cu));
        }

        if (primary == SqliteIoErr)
        {
            return new IOException($"EIO: {msg}", unchecked((int)0x80070005u));
        }

        return new InvalidOperationException(msg);
    }

    static IntPtr OpenDb(Api api, string dbPath, int flags)
    {
        var pathBytes = ToUtf8Z(dbPath);
        IntPtr db = IntPtr.Zero;
        fixed (byte* pPath = pathBytes)
        {
            var rc = api.OpenV2(pPath, &db, flags, null);
            if (rc != SqliteOk)
            {
                var ex = MapSqliteError(api, db, rc, $"sqlite3_open_v2({Path.GetFileName(dbPath)})");
                if (db != IntPtr.Zero) _ = api.Close(db);
                throw ex;
            }
        }

        return db;
    }

    static void ExecuteStatements(Api api, IntPtr db, string sql)
    {
        var sqlBytes = ToUtf8Z(sql);
        fixed (byte* pSql = sqlBytes)
        {
            var cursor = pSql;
            var end = pSql + sqlBytes.Length - 1;
            while (cursor < end)
            {
                IntPtr stmt = IntPtr.Zero;
                IntPtr tail = IntPtr.Zero;
                var rc = api.PrepareV2(db, cursor, (int)(end - cursor), &stmt, &tail);
                if (rc != SqliteOk)
                {
                    throw MapSqliteError(api, db, rc, "sqlite3_prepare_v2");
                }

                if (stmt != IntPtr.Zero)
                {
                    try
                    {
                        while (true)
                        {
                            var stepRc = api.Step(stmt);
                            if (stepRc == SqliteRow) continue;
                            if (stepRc == SqliteDone) break;
                            throw MapSqliteError(api, db, stepRc, "sqlite3_step");
                        }
                    }
                    finally
                    {
                        _ = api.FinalizeStmt(stmt);
                    }
                }

                if (tail == IntPtr.Zero || (byte*)tail <= cursor) break;
                cursor = (byte*)tail;
            }
        }
    }

    /// <summary>
    /// Executes Phase A SQLite WAL truncate:
    /// <c>PRAGMA busy_timeout = &lt;ms&gt;; PRAGMA locking_mode = EXCLUSIVE; PRAGMA wal_checkpoint(TRUNCATE);</c>.
    /// </summary>
    public static SqliteCheckpointResult CheckpointWalTruncate(string dbPath, int busyTimeoutMs)
    {
        var api = RequireApi();
        var db = OpenDb(api, dbPath, SqliteOpenReadWrite);
        try
        {
            var timeout = Math.Max(0, busyTimeoutMs);
            _ = api.BusyTimeout(db, timeout);
            ExecuteStatements(api, db, $"PRAGMA busy_timeout = {timeout}; PRAGMA locking_mode = EXCLUSIVE;");

            var sqlBytes = ToUtf8Z("PRAGMA wal_checkpoint(TRUNCATE);");
            IntPtr stmt = IntPtr.Zero;
            fixed (byte* pSql = sqlBytes)
            {
                var prepRc = api.PrepareV2(db, pSql, sqlBytes.Length - 1, &stmt, null);
                if (prepRc != SqliteOk)
                {
                    throw MapSqliteError(api, db, prepRc, "PRAGMA wal_checkpoint(TRUNCATE)");
                }
            }

            try
            {
                var stepRc = api.Step(stmt);
                if (stepRc == SqliteRow)
                {
                    var busy = api.ColumnInt(stmt, 0);
                    var log = api.ColumnInt(stmt, 1);
                    var checkpointed = api.ColumnInt(stmt, 2);
                    // Finish stepping so statement resets cleanly before finalize/close.
                    _ = api.Step(stmt);
                    return new SqliteCheckpointResult(busy, log, checkpointed);
                }

                if (stepRc == SqliteDone)
                {
                    throw new InvalidOperationException($"PRAGMA wal_checkpoint(TRUNCATE) returned no row for {Path.GetFileName(dbPath)}");
                }

                throw MapSqliteError(api, db, stepRc, "PRAGMA wal_checkpoint(TRUNCATE)");
            }
            finally
            {
                _ = api.FinalizeStmt(stmt);
            }
        }
        finally
        {
            _ = api.Close(db);
        }
    }

    static bool HasNonEmptyWal(string dbPath)
    {
        try
        {
            var info = new FileInfo($"{dbPath}-wal");
            return info.Exists && info.Length > 0;
        }
        catch (IOException)
        {
            return false;
        }
    }

    static IntPtr OpenForReadCheck(Api api, string dbPath)
    {
        var fullPath = Path.GetFullPath(dbPath);
        if (!HasNonEmptyWal(fullPath))
        {
            var uri = new Uri(fullPath).AbsoluteUri + "?immutable=1";
            return OpenDb(api, uri, SqliteOpenReadOnly | SqliteOpenUri);
        }

        var db = OpenDb(api, fullPath, SqliteOpenReadWrite);
        try
        {
            ExecuteStatements(api, db, "PRAGMA query_only = ON;");
            return db;
        }
        catch
        {
            _ = api.Close(db);
            throw;
        }
    }

    /// <summary>Opens the database read-only and asserts <c>PRAGMA quick_check</c> returns a single <c>"ok"</c> row.</summary>
    public static void VerifyQuickCheck(string dbPath)
    {
        var api = RequireApi();
        IntPtr db = IntPtr.Zero;
        try
        {
            db = OpenForReadCheck(api, dbPath);
            var rows = QuerySingleColumnStrings(api, db, "PRAGMA quick_check;");
            if (rows.Count != 1 || rows[0] != "ok")
            {
                var detail = rows.Count > 0 ? string.Join("; ", rows) : "empty result";
                throw new MigrationVerificationException(
                    $"SQLite PRAGMA quick_check failed for {Path.GetFileName(dbPath)}: {detail}",
                    dbPath);
            }
        }
        catch (InvalidOperationException ex)
        {
            throw new MigrationVerificationException(
                $"SQLite PRAGMA quick_check failed for {Path.GetFileName(dbPath)}: {ex.Message}",
                dbPath);
        }
        finally
        {
            if (db != IntPtr.Zero) _ = api.Close(db);
        }
    }

    /// <summary>
    /// Opens the database read-only and performs a fast (&lt; 10 ms) schema and version check
    /// (<c>SELECT count(*) FROM sqlite_schema;</c> and <c>PRAGMA user_version;</c> matching
    /// <paramref name="expectedUserVersion"/>) for large restored SQLite databases whose header
    /// and sampled blocks were already verified against <c>sqliteMeta</c>.
    /// </summary>
    public static void VerifyFastSchema(string dbPath, long expectedUserVersion)
    {
        var api = RequireApi();
        IntPtr db = IntPtr.Zero;
        try
        {
            db = OpenForReadCheck(api, dbPath);

            var schemaRows = QuerySingleColumnStrings(api, db, "SELECT count(*) FROM sqlite_schema;");
            if (schemaRows.Count != 1
                || !long.TryParse(schemaRows[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var schemaCount)
                || schemaCount < 0)
            {
                var detail = schemaRows.Count > 0 ? string.Join("; ", schemaRows) : "empty result";
                throw new MigrationVerificationException(
                    $"SQLite fast schema check failed for {Path.GetFileName(dbPath)}: unexpected sqlite_schema count ({detail})",
                    dbPath);
            }

            var versionRows = QuerySingleColumnStrings(api, db, "PRAGMA user_version;");
            if (versionRows.Count != 1
                || !long.TryParse(versionRows[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var actualUserVersion))
            {
                var detail = versionRows.Count > 0 ? string.Join("; ", versionRows) : "empty result";
                throw new MigrationVerificationException(
                    $"SQLite fast schema check failed for {Path.GetFileName(dbPath)}: unexpected PRAGMA user_version ({detail})",
                    dbPath);
            }

            var userVersionMatches = actualUserVersion == expectedUserVersion
                || (actualUserVersion < 0 && unchecked((uint)actualUserVersion) == expectedUserVersion);
            if (!userVersionMatches)
            {
                throw new MigrationVerificationException(
                    $"SQLite fast schema check failed for {Path.GetFileName(dbPath)}: PRAGMA user_version returned {actualUserVersion}, expected {expectedUserVersion}",
                    dbPath);
            }
        }
        catch (InvalidOperationException ex)
        {
            throw new MigrationVerificationException(
                $"SQLite fast schema check failed for {Path.GetFileName(dbPath)}: {ex.Message}",
                dbPath);
        }
        finally
        {
            if (db != IntPtr.Zero) _ = api.Close(db);
        }
    }

    static List<string> QuerySingleColumnStrings(Api api, IntPtr db, string sql)
    {
        var sqlBytes = ToUtf8Z(sql);
        IntPtr stmt = IntPtr.Zero;
        fixed (byte* pSql = sqlBytes)
        {
            var prepRc = api.PrepareV2(db, pSql, sqlBytes.Length - 1, &stmt, null);
            if (prepRc != SqliteOk)
            {
                throw MapSqliteError(api, db, prepRc, sql);
            }
        }

        try
        {
            var rows = new List<string>();
            while (true)
            {
                var stepRc = api.Step(stmt);
                if (stepRc == SqliteRow)
                {
                    var textPtr = api.ColumnText(stmt, 0);
                    rows.Add(textPtr is null ? "" : Marshal.PtrToStringUTF8((IntPtr)textPtr) ?? "");
                    continue;
                }

                if (stepRc == SqliteDone) break;
                throw MapSqliteError(api, db, stepRc, sql);
            }

            return rows;
        }
        finally
        {
            _ = api.FinalizeStmt(stmt);
        }
    }

    /// <summary>Internal connection handle used by tests for real WAL traffic, lock contention, and integrity checks.</summary>
    internal sealed class Connection : IDisposable
    {
        readonly Api api;
        IntPtr db;

        public Connection(string dbPath, bool readOnly = false)
        {
            api = RequireApi();
            db = readOnly
                ? OpenForReadCheck(api, dbPath)
                : OpenDb(api, dbPath, SqliteOpenReadWrite | SqliteOpenCreate);
        }

        public void Execute(string sql) => ExecuteStatements(api, db, sql);

        public IReadOnlyList<string> QueryStrings(string sql) => QuerySingleColumnStrings(api, db, sql);

        public int QueryInt(string sql)
        {
            var rows = QuerySingleColumnStrings(api, db, sql);
            if (rows.Count == 0) throw new InvalidOperationException($"Query returned no rows: {sql}");
            return int.Parse(rows[0], System.Globalization.CultureInfo.InvariantCulture);
        }

        public void Dispose()
        {
            if (db == IntPtr.Zero) return;
            _ = api.Close(db);
            db = IntPtr.Zero;
        }
    }
}
