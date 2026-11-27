using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace DictionaryApp.Core
{
    /// <summary>
    /// Zero-dependency P/Invoke bindings for Windows built-in C:\Windows\System32\winsqlite3.dll.
    /// Note: winsqlite3.dll uses WINAPI (__stdcall), unlike third-party sqlite3 builds.
    /// </summary>
    internal static unsafe partial class WinSqlite3
    {
        private const string DllName = "winsqlite3.dll";

        public const int SQLITE_OK = 0;
        public const int SQLITE_ROW = 100;
        public const int SQLITE_DONE = 101;
        public const int SQLITE_NULL = 5;

        public const int SQLITE_OPEN_READONLY = 0x00000001;
        public const int SQLITE_OPEN_NOMUTEX = 0x00008000;

        // Instructs SQLite to copy bound parameter bytes immediately so stack buffers can unwind safely.
        public static readonly nint SQLITE_TRANSIENT = -1;

        [LibraryImport(DllName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
        public static partial int sqlite3_open_v2(byte* filename, out nint ppDb, int flags, nint zVfs);

        [LibraryImport(DllName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
        public static partial int sqlite3_close_v2(nint db);

        [LibraryImport(DllName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
        public static partial int sqlite3_exec(nint db, byte* sql, nint callback, nint arg, out nint errmsg);

        [LibraryImport(DllName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
        public static partial void sqlite3_free(nint ptr);

        [LibraryImport(DllName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
        public static partial int sqlite3_prepare_v2(nint db, byte* zSql, int nByte, out nint ppStmt, nint pzTail);

        [LibraryImport(DllName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
        public static partial int sqlite3_step(nint pStmt);

        [LibraryImport(DllName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
        public static partial int sqlite3_reset(nint pStmt);

        [LibraryImport(DllName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
        public static partial int sqlite3_clear_bindings(nint pStmt);

        [LibraryImport(DllName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
        public static partial int sqlite3_finalize(nint pStmt);

        [LibraryImport(DllName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
        public static partial int sqlite3_bind_text(nint pStmt, int index, byte* value, int nBytes, nint destructor);

        [LibraryImport(DllName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
        public static partial int sqlite3_bind_int(nint pStmt, int index, int value);

        [LibraryImport(DllName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
        public static partial int sqlite3_bind_int64(nint pStmt, int index, long value);

        [LibraryImport(DllName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
        public static partial byte* sqlite3_column_text(nint pStmt, int iCol);

        [LibraryImport(DllName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
        public static partial int sqlite3_column_bytes(nint pStmt, int iCol);

        [LibraryImport(DllName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
        public static partial long sqlite3_column_int64(nint pStmt, int iCol);

        [LibraryImport(DllName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
        public static partial int sqlite3_column_type(nint pStmt, int iCol);

        [LibraryImport(DllName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
        public static partial byte* sqlite3_errmsg(nint db);

        public static string GetErrorMessage(nint db) =>
            db == 0 ? "SQLite handle is null." : (Marshal.PtrToStringUTF8((nint)sqlite3_errmsg(db)) ?? "Unknown SQLite error.");

        public static int OpenReadOnly(string path, out SqliteDbHandle handle)
        {
            int maxBytes = Encoding.UTF8.GetMaxByteCount(path.Length) + 1;
            Span<byte> buffer = maxBytes <= 512 ? stackalloc byte[512] : new byte[maxBytes];
            int written = Encoding.UTF8.GetBytes(path.AsSpan(), buffer);
            buffer[written] = 0;

            fixed (byte* ptr = buffer)
            {
                int rc = sqlite3_open_v2(ptr, out nint rawDb, SQLITE_OPEN_READONLY | SQLITE_OPEN_NOMUTEX, 0);
                handle = new SqliteDbHandle(rawDb);
                return rc;
            }
        }

        public static void ExecuteNonQuery(SqliteDbHandle db, ReadOnlySpan<char> sql)
        {
            int maxBytes = Encoding.UTF8.GetMaxByteCount(sql.Length) + 1;
            Span<byte> buffer = maxBytes <= 512 ? stackalloc byte[512] : new byte[maxBytes];
            int written = Encoding.UTF8.GetBytes(sql, buffer);
            buffer[written] = 0;

            fixed (byte* ptr = buffer)
            {
                int rc = sqlite3_exec(db.DangerousGetHandle(), ptr, 0, 0, out nint errMsg);
                if (errMsg != 0)
                {
                    sqlite3_free(errMsg);
                }

                if (rc != SQLITE_OK)
                {
                    throw new InvalidOperationException($"SQLite exec failed ({rc}): {GetErrorMessage(db.DangerousGetHandle())}");
                }
            }
        }

        public static SqliteStmtHandle Prepare(SqliteDbHandle db, string sql)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(sql + "\0");
            fixed (byte* ptr = utf8)
            {
                int rc = sqlite3_prepare_v2(db.DangerousGetHandle(), ptr, utf8.Length - 1, out nint rawStmt, 0);
                if (rc != SQLITE_OK || rawStmt == 0)
                {
                    throw new InvalidOperationException($"SQLite prepare failed ({rc}): {GetErrorMessage(db.DangerousGetHandle())}");
                }

                return new SqliteStmtHandle(rawStmt);
            }
        }

        public static void BindText(SqliteStmtHandle stmt, int index, ReadOnlySpan<char> value)
        {
            int maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length) + 1;
            Span<byte> buffer = maxBytes <= 512 ? stackalloc byte[512] : new byte[maxBytes];
            int written = Encoding.UTF8.GetBytes(value, buffer);
            buffer[written] = 0;

            fixed (byte* ptr = buffer)
            {
                int rc = sqlite3_bind_text(stmt.DangerousGetHandle(), index, ptr, written, SQLITE_TRANSIENT);
                if (rc != SQLITE_OK)
                {
                    throw new InvalidOperationException($"SQLite bind_text failed ({rc}).");
                }
            }
        }

        public static void BindInt(SqliteStmtHandle stmt, int index, int value)
        {
            int rc = sqlite3_bind_int(stmt.DangerousGetHandle(), index, value);
            if (rc != SQLITE_OK)
            {
                throw new InvalidOperationException($"SQLite bind_int failed ({rc}).");
            }
        }

        public static void BindInt64(SqliteStmtHandle stmt, int index, long value)
        {
            int rc = sqlite3_bind_int64(stmt.DangerousGetHandle(), index, value);
            if (rc != SQLITE_OK)
            {
                throw new InvalidOperationException($"SQLite bind_int64 failed ({rc}).");
            }
        }

        public static long GetColumnInt64(SqliteStmtHandle stmt, int col)
        {
            nint raw = stmt.DangerousGetHandle();
            return sqlite3_column_type(raw, col) == SQLITE_NULL ? 0L : sqlite3_column_int64(raw, col);
        }

        public static string GetColumnString(SqliteStmtHandle stmt, int col)
        {
            nint raw = stmt.DangerousGetHandle();
            if (sqlite3_column_type(raw, col) == SQLITE_NULL)
            {
                return string.Empty;
            }

            // SQLite requires calling sqlite3_column_text before sqlite3_column_bytes.
            byte* ptr = sqlite3_column_text(raw, col);
            int len = sqlite3_column_bytes(raw, col);
            return ptr == null || len <= 0 ? string.Empty : Encoding.UTF8.GetString(ptr, len);
        }
    }

    internal sealed class SqliteDbHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SqliteDbHandle(nint handle) : base(ownsHandle: true)
        {
            SetHandle(handle);
        }

        protected override bool ReleaseHandle() => WinSqlite3.sqlite3_close_v2(handle) == WinSqlite3.SQLITE_OK;
    }

    internal sealed class SqliteStmtHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SqliteStmtHandle(nint handle) : base(ownsHandle: true)
        {
            SetHandle(handle);
        }

        public void Reset()
        {
            if (!IsInvalid && !IsClosed)
            {
                WinSqlite3.sqlite3_reset(handle);
                WinSqlite3.sqlite3_clear_bindings(handle);
            }
        }

        protected override bool ReleaseHandle() => WinSqlite3.sqlite3_finalize(handle) == WinSqlite3.SQLITE_OK;
    }
}
