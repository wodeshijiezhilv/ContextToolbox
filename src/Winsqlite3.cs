// Winsqlite3.cs
// 零第三方依赖封装 Windows 10/11 系统内置 winsqlite3.dll（System32）
// 注意：
//   - 全部导出采用 CallingConvention.Cdecl
//   - sqlite3_column_text / sqlite3_errmsg 返回库内托管指针，必须以 IntPtr 接收再按 UTF-8 手动解码，严禁封送为 string
//   - 字符串参数全部转为 UTF-8 字节数组并传入 SQLITE_TRANSIENT (-1)
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ContextToolbox
{
    internal class SqliteProbeResult
    {
        public bool Available;
        public string DllPath;
        public string Version;
        public string Error;
    }

    internal static class WinSqliteNative
    {
        public const int SQLITE_OK = 0;
        public const int SQLITE_ROW = 100;
        public const int SQLITE_DONE = 101;
        public const int SQLITE_NULL = 5;

        public const int SQLITE_OPEN_READONLY = 0x00000001;
        public const int SQLITE_OPEN_READWRITE = 0x00000002;
        public const int SQLITE_OPEN_CREATE = 0x00000004;
        public const int SQLITE_OPEN_FULLMUTEX = 0x00010000;

        public static readonly IntPtr SQLITE_TRANSIENT = new IntPtr(-1);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern uint GetModuleFileName(IntPtr hModule, StringBuilder lpFilename, uint nSize);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr sqlite3_libversion();

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_open_v2(byte[] filename, out IntPtr ppDb, int flags, IntPtr zVfs);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_close_v2(IntPtr db);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr callback, IntPtr arg, out IntPtr errmsg);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void sqlite3_free(IntPtr ptr);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_prepare_v2(IntPtr db, byte[] zSql, int nByte, out IntPtr ppStmt, out IntPtr pzTail);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_step(IntPtr stmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_finalize(IntPtr stmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_reset(IntPtr stmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_bind_null(IntPtr stmt, int index);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_bind_int(IntPtr stmt, int index, int value);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_bind_int64(IntPtr stmt, int index, long value);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_bind_text(IntPtr stmt, int index, byte[] value, int len, IntPtr destructor);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_column_type(IntPtr stmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_column_int(IntPtr stmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern long sqlite3_column_int64(IntPtr stmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr sqlite3_column_text(IntPtr stmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_column_bytes(IntPtr stmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr sqlite3_errmsg(IntPtr db);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_extended_errcode(IntPtr db);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern long sqlite3_last_insert_rowid(IntPtr db);

        public static string ReadUtf8Z(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return "";
            var bytes = new List<byte>();
            int off = 0;
            while (off < 65536)
            {
                byte b = Marshal.ReadByte(ptr, off++);
                if (b == 0) break;
                bytes.Add(b);
            }
            return bytes.Count == 0 ? "" : Encoding.UTF8.GetString(bytes.ToArray());
        }

        public static byte[] ToUtf8Z(string s)
        {
            byte[] data = Encoding.UTF8.GetBytes(s ?? "");
            byte[] z = new byte[data.Length + 1];
            Buffer.BlockCopy(data, 0, z, 0, data.Length);
            return z;
        }
    }

    internal sealed class SqliteStmt : IDisposable
    {
        readonly IntPtr _db;
        IntPtr _stmt;

        internal SqliteStmt(IntPtr db, IntPtr stmt)
        {
            _db = db;
            _stmt = stmt;
        }

        public void BindNull(int index)
        {
            Check(WinSqliteNative.sqlite3_bind_null(_stmt, index));
        }

        public void BindInt(int index, int value)
        {
            Check(WinSqliteNative.sqlite3_bind_int(_stmt, index, value));
        }

        public void BindInt64(int index, long value)
        {
            Check(WinSqliteNative.sqlite3_bind_int64(_stmt, index, value));
        }

        public void BindNullableInt64(int index, long? value)
        {
            if (value.HasValue) BindInt64(index, value.Value);
            else BindNull(index);
        }

        public void BindText(int index, string value)
        {
            if (value == null)
            {
                BindNull(index);
                return;
            }
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            if (utf8.Length == 0)
            {
                Check(WinSqliteNative.sqlite3_bind_text(_stmt, index, new byte[] { 0 }, 0, WinSqliteNative.SQLITE_TRANSIENT));
            }
            else
            {
                Check(WinSqliteNative.sqlite3_bind_text(_stmt, index, utf8, utf8.Length, WinSqliteNative.SQLITE_TRANSIENT));
            }
        }

        public bool Step()
        {
            int rc = WinSqliteNative.sqlite3_step(_stmt);
            if (rc == WinSqliteNative.SQLITE_ROW) return true;
            if (rc == WinSqliteNative.SQLITE_DONE) return false;
            throw new Exception(SqliteDb.FormatError(_db, rc));
        }

        public void ExecuteNonQuery()
        {
            while (Step()) { }
        }

        public bool IsNull(int col)
        {
            return WinSqliteNative.sqlite3_column_type(_stmt, col) == WinSqliteNative.SQLITE_NULL;
        }

        public int GetInt(int col)
        {
            return IsNull(col) ? 0 : WinSqliteNative.sqlite3_column_int(_stmt, col);
        }

        public long GetInt64(int col)
        {
            return IsNull(col) ? 0L : WinSqliteNative.sqlite3_column_int64(_stmt, col);
        }

        public long? GetNullableInt64(int col)
        {
            return IsNull(col) ? (long?)null : WinSqliteNative.sqlite3_column_int64(_stmt, col);
        }

        public string GetText(int col)
        {
            if (IsNull(col)) return null;
            IntPtr ptr = WinSqliteNative.sqlite3_column_text(_stmt, col);
            int len = WinSqliteNative.sqlite3_column_bytes(_stmt, col);
            if (ptr == IntPtr.Zero || len <= 0) return "";
            byte[] buf = new byte[len];
            Marshal.Copy(ptr, buf, 0, len);
            return Encoding.UTF8.GetString(buf);
        }

        void Check(int rc)
        {
            if (rc != WinSqliteNative.SQLITE_OK)
                throw new Exception(SqliteDb.FormatError(_db, rc));
        }

        public void Dispose()
        {
            if (_stmt != IntPtr.Zero)
            {
                WinSqliteNative.sqlite3_finalize(_stmt);
                _stmt = IntPtr.Zero;
            }
        }
    }

    internal sealed class SqliteDb : IDisposable
    {
        IntPtr _db;

        private SqliteDb(IntPtr db)
        {
            _db = db;
        }

        public static SqliteProbeResult Probe()
        {
            var r = new SqliteProbeResult();
            try
            {
                string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
                string expected = Path.Combine(sys32, "winsqlite3.dll");
                if (!File.Exists(expected))
                {
                    r.Error = "系统目录未找到 winsqlite3.dll（需要 Windows 10 1803+）";
                    return r;
                }
                IntPtr hMod = WinSqliteNative.LoadLibrary(expected);
                if (hMod == IntPtr.Zero)
                {
                    r.Error = "LoadLibrary 加载 winsqlite3.dll 失败（错误码 " + Marshal.GetLastWin32Error() + "）";
                    return r;
                }
                var sb = new StringBuilder(512);
                WinSqliteNative.GetModuleFileName(hMod, sb, (uint)sb.Capacity);
                r.DllPath = sb.ToString();
                if (!r.DllPath.StartsWith(sys32, StringComparison.OrdinalIgnoreCase))
                {
                    r.Error = "winsqlite3.dll 加载路径异常：" + r.DllPath;
                    return r;
                }
                r.Version = WinSqliteNative.ReadUtf8Z(WinSqliteNative.sqlite3_libversion());

                using (var mem = Open(":memory:", false))
                {
                    long fk = mem.QueryScalarInt64("PRAGMA foreign_keys;");
                    if (fk != 1) { r.Error = "foreign_keys 启用校验失败"; return r; }
                }
                r.Available = true;
                return r;
            }
            catch (Exception ex)
            {
                r.Error = ex.Message;
                return r;
            }
        }

        public static SqliteDb Open(string dbPath, bool readOnly)
        {
            string sys32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "winsqlite3.dll");
            if (File.Exists(sys32)) WinSqliteNative.LoadLibrary(sys32);

            if (!readOnly && dbPath != ":memory:")
            {
                string dir = Path.GetDirectoryName(dbPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }

            int flags = readOnly
                ? (WinSqliteNative.SQLITE_OPEN_READONLY | WinSqliteNative.SQLITE_OPEN_FULLMUTEX)
                : (WinSqliteNative.SQLITE_OPEN_READWRITE | WinSqliteNative.SQLITE_OPEN_CREATE | WinSqliteNative.SQLITE_OPEN_FULLMUTEX);

            IntPtr db;
            int rc = WinSqliteNative.sqlite3_open_v2(WinSqliteNative.ToUtf8Z(dbPath), out db, flags, IntPtr.Zero);
            if (rc != WinSqliteNative.SQLITE_OK)
            {
                string msg = db != IntPtr.Zero ? FormatError(db, rc) : ("sqlite3_open_v2 失败 (" + rc + ")");
                if (db != IntPtr.Zero) WinSqliteNative.sqlite3_close_v2(db);
                throw new Exception(msg);
            }

            var wrapper = new SqliteDb(db);
            wrapper.Exec("PRAGMA foreign_keys = ON;");
            wrapper.Exec("PRAGMA busy_timeout = 5000;");
            return wrapper;
        }

        public void Exec(string sql)
        {
            IntPtr errPtr;
            int rc = WinSqliteNative.sqlite3_exec(_db, WinSqliteNative.ToUtf8Z(sql), IntPtr.Zero, IntPtr.Zero, out errPtr);
            if (rc != WinSqliteNative.SQLITE_OK)
            {
                string msg = errPtr != IntPtr.Zero ? WinSqliteNative.ReadUtf8Z(errPtr) : FormatError(_db, rc);
                if (errPtr != IntPtr.Zero) WinSqliteNative.sqlite3_free(errPtr);
                throw new Exception(msg);
            }
        }

        public SqliteStmt Prepare(string sql)
        {
            IntPtr stmt, tail;
            byte[] utf8 = WinSqliteNative.ToUtf8Z(sql);
            int rc = WinSqliteNative.sqlite3_prepare_v2(_db, utf8, utf8.Length - 1, out stmt, out tail);
            if (rc != WinSqliteNative.SQLITE_OK)
                throw new Exception(FormatError(_db, rc));
            return new SqliteStmt(_db, stmt);
        }

        public long QueryScalarInt64(string sql)
        {
            using (var st = Prepare(sql))
                return st.Step() ? st.GetInt64(0) : 0;
        }

        public string QueryScalarText(string sql)
        {
            using (var st = Prepare(sql))
                return st.Step() ? st.GetText(0) : null;
        }

        public long LastInsertRowId()
        {
            return WinSqliteNative.sqlite3_last_insert_rowid(_db);
        }

        public void RunInTransaction(Action action)
        {
            Exec("BEGIN IMMEDIATE;");
            try
            {
                action();
                Exec("COMMIT;");
            }
            catch
            {
                try { Exec("ROLLBACK;"); } catch { }
                throw;
            }
        }

        internal static string FormatError(IntPtr db, int rc)
        {
            int ext = WinSqliteNative.sqlite3_extended_errcode(db);
            string msg = WinSqliteNative.ReadUtf8Z(WinSqliteNative.sqlite3_errmsg(db));
            return string.Format("SQLite 错误 ({0}/{1}): {2}", rc, ext, msg);
        }

        public void Dispose()
        {
            if (_db != IntPtr.Zero)
            {
                WinSqliteNative.sqlite3_close_v2(_db);
                _db = IntPtr.Zero;
            }
        }
    }
}
