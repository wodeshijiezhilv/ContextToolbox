// AuditLedgerStore.cs
// 工具箱统一 SQLite 操作台账与密钥备忘库（零第三方依赖，基于 winsqlite3.dll）
// 路径：便携模式位于 <根目录>\data\toolbox_audit.db，默认位于 %LOCALAPPDATA%\ContextToolbox\data\toolbox_audit.db
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ContextToolbox
{
    internal class AuditRecord
    {
        public long Id;
        public string CreatedAt;
        public string Module;
        public string Action;
        public string SourcePath;
        public string OutputPath;
        public string Algorithm;
        public string ParamInfo;
        public string SecretSeed;
        public string Status;
        public string Detail;
    }

    internal static class AuditLedgerStore
    {
        static readonly object SyncLock = new object();
        static bool _schemaReady;

        static IntPtr OpenDb()
        {
            string dbPath = AppPaths.AuditDbPath;
            string dir = Path.GetDirectoryName(dbPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            IntPtr db;
            int flags = WinSqliteNative.SQLITE_OPEN_READWRITE | WinSqliteNative.SQLITE_OPEN_CREATE | WinSqliteNative.SQLITE_OPEN_FULLMUTEX;
            int rc = WinSqliteNative.sqlite3_open_v2(WinSqliteNative.ToUtf8Z(dbPath), out db, flags, IntPtr.Zero);
            if (rc != WinSqliteNative.SQLITE_OK || db == IntPtr.Zero)
            {
                if (db != IntPtr.Zero) WinSqliteNative.sqlite3_close_v2(db);
                return IntPtr.Zero;
            }
            if (!_schemaReady)
            {
                ExecSql(db, "PRAGMA journal_mode=WAL;");
                ExecSql(db,
                    "CREATE TABLE IF NOT EXISTS operation_records (" +
                    "id INTEGER PRIMARY KEY AUTOINCREMENT," +
                    "created_at TEXT NOT NULL," +
                    "module TEXT NOT NULL," +
                    "action TEXT NOT NULL," +
                    "source_path TEXT NOT NULL," +
                    "output_path TEXT NOT NULL," +
                    "algorithm TEXT NOT NULL," +
                    "param_info TEXT NOT NULL," +
                    "secret_seed TEXT NOT NULL," +
                    "status TEXT NOT NULL," +
                    "detail TEXT NOT NULL);");
                ExecSql(db, "CREATE INDEX IF NOT EXISTS idx_op_module_time ON operation_records(module, id DESC);");
                _schemaReady = true;
            }
            return db;
        }

        static void ExecSql(IntPtr db, string sql)
        {
            IntPtr err;
            WinSqliteNative.sqlite3_exec(db, WinSqliteNative.ToUtf8Z(sql), IntPtr.Zero, IntPtr.Zero, out err);
            if (err != IntPtr.Zero) WinSqliteNative.sqlite3_free(err);
        }

        static void BindText(IntPtr stmt, int idx, string val)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(val ?? "");
            WinSqliteNative.sqlite3_bind_text(stmt, idx, utf8, utf8.Length, WinSqliteNative.SQLITE_TRANSIENT);
        }

        static string ReadColText(IntPtr stmt, int col)
        {
            if (WinSqliteNative.sqlite3_column_type(stmt, col) == WinSqliteNative.SQLITE_NULL) return "";
            return WinSqliteNative.ReadUtf8Z(WinSqliteNative.sqlite3_column_text(stmt, col));
        }

        public static void Record(
            string module,
            string action,
            string sourcePath,
            string outputPath,
            string algorithm,
            string paramInfo,
            string secretSeed,
            string status,
            string detail)
        {
            lock (SyncLock)
            {
                IntPtr db = IntPtr.Zero;
                IntPtr stmt = IntPtr.Zero;
                try
                {
                    db = OpenDb();
                    if (db == IntPtr.Zero) return;
                    string sql =
                        "INSERT INTO operation_records " +
                        "(created_at, module, action, source_path, output_path, algorithm, param_info, secret_seed, status, detail) " +
                        "VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?);";
                    IntPtr tail;
                    if (WinSqliteNative.sqlite3_prepare_v2(db, WinSqliteNative.ToUtf8Z(sql), -1, out stmt, out tail) != WinSqliteNative.SQLITE_OK)
                        return;

                    BindText(stmt, 1, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                    BindText(stmt, 2, module ?? "");
                    BindText(stmt, 3, action ?? "");
                    BindText(stmt, 4, sourcePath ?? "");
                    BindText(stmt, 5, outputPath ?? "");
                    BindText(stmt, 6, algorithm ?? "");
                    BindText(stmt, 7, paramInfo ?? "");
                    BindText(stmt, 8, secretSeed ?? "");
                    BindText(stmt, 9, status ?? "ok");
                    BindText(stmt, 10, detail ?? "");
                    WinSqliteNative.sqlite3_step(stmt);
                }
                catch { }
                finally
                {
                    if (stmt != IntPtr.Zero) try { WinSqliteNative.sqlite3_finalize(stmt); } catch { }
                    if (db != IntPtr.Zero) try { WinSqliteNative.sqlite3_close_v2(db); } catch { }
                }
            }
        }

        public static List<AuditRecord> QueryRecent(string moduleFilter, string keyword, int limit)
        {
            var list = new List<AuditRecord>();
            lock (SyncLock)
            {
                IntPtr db = IntPtr.Zero;
                IntPtr stmt = IntPtr.Zero;
                try
                {
                    db = OpenDb();
                    if (db == IntPtr.Zero) return list;

                    bool hasMod = !string.IsNullOrEmpty(moduleFilter);
                    bool hasKw = !string.IsNullOrEmpty(keyword);
                    var sb = new StringBuilder();
                    sb.Append("SELECT id, created_at, module, action, source_path, output_path, algorithm, param_info, secret_seed, status, detail FROM operation_records WHERE 1=1");
                    if (hasMod) sb.Append(" AND module = ?");
                    if (hasKw) sb.Append(" AND (source_path LIKE ? OR output_path LIKE ? OR secret_seed LIKE ? OR algorithm LIKE ? OR detail LIKE ?)");
                    sb.Append(" ORDER BY id DESC LIMIT ?;");

                    IntPtr tail;
                    if (WinSqliteNative.sqlite3_prepare_v2(db, WinSqliteNative.ToUtf8Z(sb.ToString()), -1, out stmt, out tail) != WinSqliteNative.SQLITE_OK)
                        return list;

                    int idx = 1;
                    if (hasMod) BindText(stmt, idx++, moduleFilter);
                    if (hasKw)
                    {
                        string pat = "%" + keyword.Trim() + "%";
                        for (int k = 0; k < 5; k++) BindText(stmt, idx++, pat);
                    }
                    WinSqliteNative.sqlite3_bind_int(stmt, idx, Math.Max(1, Math.Min(1000, limit)));

                    while (WinSqliteNative.sqlite3_step(stmt) == WinSqliteNative.SQLITE_ROW)
                    {
                        list.Add(new AuditRecord
                        {
                            Id = WinSqliteNative.sqlite3_column_int64(stmt, 0),
                            CreatedAt = ReadColText(stmt, 1),
                            Module = ReadColText(stmt, 2),
                            Action = ReadColText(stmt, 3),
                            SourcePath = ReadColText(stmt, 4),
                            OutputPath = ReadColText(stmt, 5),
                            Algorithm = ReadColText(stmt, 6),
                            ParamInfo = ReadColText(stmt, 7),
                            SecretSeed = ReadColText(stmt, 8),
                            Status = ReadColText(stmt, 9),
                            Detail = ReadColText(stmt, 10)
                        });
                    }
                }
                catch { }
                finally
                {
                    if (stmt != IntPtr.Zero) try { WinSqliteNative.sqlite3_finalize(stmt); } catch { }
                    if (db != IntPtr.Zero) try { WinSqliteNative.sqlite3_close_v2(db); } catch { }
                }
            }
            return list;
        }
    }
}
