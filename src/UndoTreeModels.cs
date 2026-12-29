// UndoTreeModels.cs
// 撤销树（Undo Tree）数据模型、Schema 定义、JSONL 清单 DTO 与只读树视图查询
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace ContextToolbox
{
    internal enum ConflictResolutionMode
    {
        Strict = 0,
        Force = 1,
        SkipConflicts = 2,
        Relocate = 3
    }

    [DataContract]
    internal class PlanItemDto
    {
        [DataMember(Name = "type")] public string Type { get; set; } // "plan_item"
        [DataMember(Name = "op_uuid")] public string OpUuid { get; set; }
        [DataMember(Name = "seq")] public int Seq { get; set; }
        [DataMember(Name = "action")] public string Action { get; set; } // copy | move | mkdir | rmdir
        [DataMember(Name = "is_dir")] public int IsDir { get; set; }
        [DataMember(Name = "src")] public string Src { get; set; }
        [DataMember(Name = "dst")] public string Dst { get; set; }
    }

    [DataContract]
    internal class ManifestLineDto
    {
        [DataMember(Name = "type")] public string Type { get; set; } // begin | item | end
        [DataMember(Name = "op_uuid", EmitDefaultValue = false)] public string OpUuid { get; set; }
        [DataMember(Name = "engine", EmitDefaultValue = false)] public string Engine { get; set; }
        [DataMember(Name = "version", EmitDefaultValue = false)] public int Version { get; set; }
        [DataMember(Name = "seq", EmitDefaultValue = false)] public int Seq { get; set; }
        [DataMember(Name = "status", EmitDefaultValue = false)] public string Status { get; set; } // done | failed | skipped
        [DataMember(Name = "bytes", EmitDefaultValue = false)] public long Bytes { get; set; }
        [DataMember(Name = "error_code", EmitDefaultValue = false)] public string ErrorCode { get; set; }
        [DataMember(Name = "error_message", EmitDefaultValue = false)] public string ErrorMessage { get; set; }
        [DataMember(Name = "exit_code", EmitDefaultValue = false)] public int ExitCode { get; set; }
        [DataMember(Name = "done", EmitDefaultValue = false)] public int Done { get; set; }
        [DataMember(Name = "failed", EmitDefaultValue = false)] public int Failed { get; set; }
    }

    [DataContract]
    internal class BatchActionDto
    {
        [DataMember(Name = "action")] public string Action { get; set; } // mkdir | move | copy | rmdir
        [DataMember(Name = "src", EmitDefaultValue = false)] public string Src { get; set; }
        [DataMember(Name = "dst", EmitDefaultValue = false)] public string Dst { get; set; }
        [DataMember(Name = "conflict", EmitDefaultValue = false)] public string Conflict { get; set; } // rename | skip | overwrite
    }

    internal static class JsonLineCodec
    {
        public static string Serialize<T>(T obj)
        {
            var ser = new DataContractJsonSerializer(typeof(T));
            using (var ms = new MemoryStream())
            {
                ser.WriteObject(ms, obj);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        public static T Deserialize<T>(string json) where T : class
        {
            if (string.IsNullOrEmpty(json)) return null;
            byte[] data = Encoding.UTF8.GetBytes(json);
            var ser = new DataContractJsonSerializer(typeof(T));
            using (var ms = new MemoryStream(data))
                return ser.ReadObject(ms) as T;
        }
    }

    internal class UndoOpNode
    {
        public long Id;
        public string OpUuid;
        public long? ParentId;
        public long? LastChildId;
        public string Kind;
        public string Title;
        public string TargetSummary;
        public string Source;
        public string State;
        public bool Undoable;
        public string Engine;
        public int? EnginePid;
        public long? EngineStartedAt;
        public int ItemCount;
        public long TotalBytes;
        public long CreatedAt;
        public long? StartedAt;
        public long? FinishedAt;
        public long UpdatedAt;
        public string ErrorCode;
        public string ErrorMessage;

        // UI 树展示字段
        public int TreeDepth;
        public string TreePrefix;
        public bool IsCurrent;
        public bool IsOnActiveChain;
    }

    internal class UndoOpItem
    {
        public long Id;
        public long OpId;
        public int Seq;
        public string Action;
        public bool IsDir;
        public string SrcPath;
        public string SrcPathKey;
        public string DstPath;
        public string DstPathKey;
        public string State;

        public string SrcVolume;
        public string SrcFileId;
        public long? SrcSize;
        public long? SrcMtimeUtc;

        public bool DstBeforeExists;
        public string DstBeforeVolume;
        public string DstBeforeFileId;
        public long? DstBeforeSize;
        public long? DstBeforeMtimeUtc;

        public string DstAfterVolume;
        public string DstAfterFileId;
        public long? DstAfterSize;
        public long? DstAfterMtimeUtc;

        public string HashSrc;
        public string HashDstBefore;
        public string HashDstAfter;
        public string HashState;
        public int Attempts;
        public string LastErrorCode;
        public string LastErrorMessage;

        // 关联 Vault 记录
        public string BeforeVaultPath;
        public string BeforeVaultState;
        public string AfterVaultPath;
        public string AfterVaultState;
    }

    internal class UndoOpEvent
    {
        public long Id;
        public long OpId;
        public long? ItemId;
        public long Ts;
        public string Event;
        public string Detail;
    }

    internal class UndoTreeSnapshot
    {
        public bool Available;
        public string ProbeError;
        public string SqliteVersion;
        public long? CurrentOpId;
        public long VaultTotalBytes;
        public long VaultEntryCount;
        public long VaultRetentionDays;
        public long VaultCapacityBytes;
        public List<UndoOpNode> Nodes = new List<UndoOpNode>();
    }

    internal class UndoExecResult
    {
        public bool Success;
        public bool HasConflict;
        public long? ConflictOpId;
        public long? ConflictItemId;
        public string ConflictReason;
        public string Message;
        public int AffectedItems;
    }

    internal class VaultCleanupPreview
    {
        public int CandidateEntries;
        public int WillExpireOps;
        public long ReclaimBytes;
    }

    internal static class UndoTreeSchema
    {
        public static string DbPath { get { return Path.Combine(AppPaths.AppDataDir, "undo_tree.db"); } }
        public static string PlansDir { get { return Path.Combine(AppPaths.AppDataDir, "plans"); } }
        public static string InboxDir { get { return Path.Combine(AppPaths.AppDataDir, "inbox"); } }

        public const string InitSqlV1 = @"
PRAGMA journal_mode = WAL;
PRAGMA synchronous = FULL;
PRAGMA wal_autocheckpoint = 1000;

BEGIN IMMEDIATE;

CREATE TABLE IF NOT EXISTS meta (
    key        TEXT PRIMARY KEY,
    value      TEXT,
    updated_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS operations (
    id                INTEGER PRIMARY KEY,
    op_uuid           TEXT    NOT NULL UNIQUE,
    parent_id         INTEGER REFERENCES operations(id),
    last_child_id     INTEGER REFERENCES operations(id),
    kind              TEXT    NOT NULL CHECK (kind IN
                          ('copy','move','rename','delete','mixed','barrier','legacy')),
    title             TEXT    NOT NULL,
    target_summary    TEXT,
    source            TEXT    NOT NULL CHECK (source IN
                          ('context_menu','ctrl_v','history','external',
                           'legacy_import','robocopy')),
    state             TEXT    NOT NULL CHECK (state IN
                          ('planned','running','applied','partially_applied',
                           'undoing','undone','partially_undone','redoing',
                           'conflict','failed','cancelled','expired',
                           'barrier','legacy')),
    undoable          INTEGER NOT NULL DEFAULT 1 CHECK (undoable IN (0,1)),
    engine            TEXT,
    engine_pid        INTEGER,
    engine_started_at INTEGER,
    item_count        INTEGER NOT NULL DEFAULT 0,
    total_bytes       INTEGER NOT NULL DEFAULT 0,
    created_at        INTEGER NOT NULL,
    started_at        INTEGER,
    finished_at       INTEGER,
    updated_at        INTEGER NOT NULL,
    error_code        TEXT,
    error_message     TEXT
);

CREATE TABLE IF NOT EXISTS items (
    id                    INTEGER PRIMARY KEY,
    op_id                 INTEGER NOT NULL REFERENCES operations(id),
    seq                   INTEGER NOT NULL,
    action                TEXT    NOT NULL CHECK (action IN
                              ('copy','move','rename','delete','mkdir','rmdir')),
    is_dir                INTEGER NOT NULL DEFAULT 0 CHECK (is_dir IN (0,1)),
    src_path              TEXT,
    src_path_key          TEXT,
    dst_path              TEXT,
    dst_path_key          TEXT,
    state                 TEXT    NOT NULL CHECK (state IN
                              ('planned','running','done','failed','skipped',
                               'undoing','undone','redoing','conflict','expired')),
    src_volume            TEXT,
    src_file_id           TEXT,
    src_size              INTEGER,
    src_mtime_utc         INTEGER,
    dst_before_exists     INTEGER NOT NULL DEFAULT 0 CHECK (dst_before_exists IN (0,1)),
    dst_before_volume     TEXT,
    dst_before_file_id    TEXT,
    dst_before_size       INTEGER,
    dst_before_mtime_utc  INTEGER,
    dst_after_volume      TEXT,
    dst_after_file_id     TEXT,
    dst_after_size        INTEGER,
    dst_after_mtime_utc   INTEGER,
    hash_src              TEXT,
    hash_dst_before       TEXT,
    hash_dst_after        TEXT,
    hash_state            TEXT    NOT NULL DEFAULT 'none' CHECK (hash_state IN
                              ('none','pending','done','failed','skipped')),
    attempts              INTEGER NOT NULL DEFAULT 0,
    last_error_code       TEXT,
    last_error_message    TEXT,
    created_at            INTEGER NOT NULL,
    updated_at            INTEGER NOT NULL,
    UNIQUE (op_id, seq)
);

CREATE TABLE IF NOT EXISTS vault_entries (
    id            INTEGER PRIMARY KEY,
    op_id         INTEGER NOT NULL REFERENCES operations(id),
    item_id       INTEGER NOT NULL REFERENCES items(id),
    role          TEXT    NOT NULL CHECK (role IN ('before_image','after_image')),
    vault_path    TEXT    NOT NULL,
    original_path TEXT    NOT NULL,
    volume_key    TEXT,
    size_bytes    INTEGER,
    state         TEXT    NOT NULL CHECK (state IN
                      ('reserved','active','restored','expired','deleted','missing')),
    created_at    INTEGER NOT NULL,
    expires_at    INTEGER,
    updated_at    INTEGER NOT NULL,
    UNIQUE (item_id, role)
);

CREATE TABLE IF NOT EXISTS op_events (
    id      INTEGER PRIMARY KEY,
    op_id   INTEGER NOT NULL REFERENCES operations(id),
    item_id INTEGER REFERENCES items(id),
    ts      INTEGER NOT NULL,
    event   TEXT    NOT NULL,
    detail  TEXT
);

CREATE TABLE IF NOT EXISTS manifest_ingests (
    op_uuid         TEXT PRIMARY KEY,
    manifest_path   TEXT NOT NULL,
    manifest_sha256 TEXT,
    result          TEXT NOT NULL CHECK (result IN ('applied','partial','failed','duplicate')),
    ingested_at     INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_operations_parent  ON operations(parent_id);
CREATE INDEX IF NOT EXISTS idx_operations_state   ON operations(state);
CREATE INDEX IF NOT EXISTS idx_operations_created ON operations(created_at);
CREATE INDEX IF NOT EXISTS idx_items_op_seq       ON items(op_id, seq);
CREATE INDEX IF NOT EXISTS idx_items_state        ON items(state);
CREATE INDEX IF NOT EXISTS idx_items_src_key      ON items(src_path_key);
CREATE INDEX IF NOT EXISTS idx_items_dst_key      ON items(dst_path_key);
CREATE INDEX IF NOT EXISTS idx_vault_state_exp    ON vault_entries(state, expires_at);
CREATE INDEX IF NOT EXISTS idx_vault_op           ON vault_entries(op_id);
CREATE INDEX IF NOT EXISTS idx_events_op_ts       ON op_events(op_id, ts);

CREATE VIEW IF NOT EXISTS v_history AS
SELECT id, op_uuid, parent_id, last_child_id, kind, title, target_summary,
       source, state, undoable, item_count, total_bytes,
       created_at, finished_at, error_code, error_message
FROM operations;

CREATE VIEW IF NOT EXISTS v_vault_usage AS
SELECT volume_key,
       COUNT(*)                      AS entry_count,
       COALESCE(SUM(size_bytes), 0)  AS total_bytes
FROM vault_entries
WHERE state = 'active'
GROUP BY volume_key;

INSERT OR IGNORE INTO meta(key, value, updated_at)
VALUES ('current_op_id', NULL, 0),
       ('vault_retention_days', '30', 0),
       ('vault_capacity_bytes', '21474836480', 0),
       ('hash_threshold_bytes', '67108864', 0);

PRAGMA user_version = 1;

COMMIT;
";
    }
}
