-- 右键工具箱 · 撤销树台账 schema v1
-- 目标库：系统 winsqlite3.dll（P/Invoke），零第三方依赖。
-- 约定：时间一律 INTEGER unix 毫秒（UTC）；路径存规范化绝对路径（不带 \\?\ 前缀，
-- 引擎执行时按需加前缀）；*_path_key 为大写规范化路径，用于外部变更匹配。
-- TransferDaemon 是唯一写入者；本脚本只在建库 / 迁移时执行。

PRAGMA journal_mode = WAL;
PRAGMA synchronous = FULL;          -- write-ahead 节点不能因断电丢失
PRAGMA foreign_keys = ON;           -- 每条连接都要设（不持久化）
PRAGMA busy_timeout = 5000;         -- 每条连接都要设（不持久化）
PRAGMA wal_autocheckpoint = 1000;

BEGIN;

-- 键值元数据：current_op_id（历史树当前指针，NULL = 站在根之前）、
-- vault_retention_days、vault_capacity_bytes、hash_threshold_bytes 等配置。
CREATE TABLE IF NOT EXISTS meta (
    key        TEXT PRIMARY KEY,
    value      TEXT,
    updated_at INTEGER NOT NULL
);

-- 一次操作 = 历史树的一个节点。parent_id 指向它发生时的上一个节点；
-- 撤销后做新操作，新节点挂在当前指针下形成分支，旧分支保留。
CREATE TABLE IF NOT EXISTS operations (
    id             INTEGER PRIMARY KEY,
    op_uuid        TEXT    NOT NULL UNIQUE,   -- IPC / 清单幂等键
    parent_id      INTEGER REFERENCES operations(id),
    last_child_id  INTEGER REFERENCES operations(id),  -- 重做时沿此子节点前进
    kind           TEXT    NOT NULL CHECK (kind IN
                       ('copy','move','rename','delete','mixed','barrier','legacy')),
    title          TEXT    NOT NULL,          -- 界面展示，如「移动文件夹」
    target_summary TEXT,                      -- 界面展示，如目标路径
    source         TEXT    NOT NULL CHECK (source IN
                       ('context_menu','ctrl_v','history','external',
                        'legacy_import','robocopy')),
    state          TEXT    NOT NULL CHECK (state IN
                       ('planned','running','applied','partially_applied',
                        'undoing','undone','partially_undone','redoing',
                        'conflict','failed','cancelled','expired',
                        'barrier','legacy')),
    undoable       INTEGER NOT NULL DEFAULT 1 CHECK (undoable IN (0,1)),
    engine         TEXT,                      -- 'builtin' / 'robocopy' 等
    engine_pid     INTEGER,                   -- 崩溃恢复时判断引擎是否还活着
    engine_started_at INTEGER,                -- 引擎启动时间戳，防 PID 复用误判
    item_count     INTEGER NOT NULL DEFAULT 0,
    total_bytes    INTEGER NOT NULL DEFAULT 0,
    created_at     INTEGER NOT NULL,
    started_at     INTEGER,
    finished_at    INTEGER,
    updated_at     INTEGER NOT NULL,
    error_code     TEXT,
    error_message  TEXT
);

-- 一次操作涉及的每个文件 / 文件夹。批量操作展开成多行挂同一节点，
-- 撤销时按 seq 逆序执行反向动作。
-- backup（before_image）与 parked（after_image）本体在 vault_entries，
-- 按 item_id + role 查询，本表不存冗余路径。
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
    -- 指纹：卷序列号 + FileId（128 位十六进制）+ 大小 + 修改时间。
    -- src_* 为操作前源状态；dst_before_* 为操作前目标状态（覆盖判定）；
    -- dst_after_* 为操作后目标状态（撤销前验指纹用）。跨卷复制 FileId 会变，
    -- 所以操作前后各记一份。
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
    -- 哈希：默认只核元信息；<64MB 文件异步补算（对象为 Vault 副本或已落位目标）。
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

-- Vault 中的备份本体。before_image = 被覆盖 / 被删除的旧文件；
-- after_image = 撤销复制时停放的新文件（供重做与防误删）。
-- 同卷进 Vault 是改名零拷贝；降级跨卷真复制且跳过备份时，
-- 对应 operation.undoable 置 0 并事前提示，不静默失去撤销能力。
CREATE TABLE IF NOT EXISTS vault_entries (
    id            INTEGER PRIMARY KEY,
    op_id         INTEGER NOT NULL REFERENCES operations(id),
    item_id       INTEGER NOT NULL REFERENCES items(id),
    role          TEXT    NOT NULL CHECK (role IN ('before_image','after_image')),
    vault_path    TEXT    NOT NULL,
    original_path TEXT    NOT NULL,
    volume_key    TEXT,                       -- 所在卷标识，容量统计用
    size_bytes    INTEGER,
    state         TEXT    NOT NULL CHECK (state IN
                      ('reserved','active','restored','expired','deleted','missing')),
    created_at    INTEGER NOT NULL,
    expires_at    INTEGER,
    updated_at    INTEGER NOT NULL,
    UNIQUE (item_id, role)
);

-- 状态流转审计日志，排查与崩溃对账用，定期修剪。
CREATE TABLE IF NOT EXISTS op_events (
    id      INTEGER PRIMARY KEY,
    op_id   INTEGER NOT NULL REFERENCES operations(id),
    item_id INTEGER REFERENCES items(id),
    ts      INTEGER NOT NULL,
    event   TEXT    NOT NULL,
    detail  TEXT
);

-- FastCopyEngine 结果清单摄入记录：以 op_uuid 幂等，
-- 重复通知 / inbox 补摄入不重复建节点、不重复推进状态。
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

-- 历史窗口列表：日期 时间 事件 目标 操作。
CREATE VIEW IF NOT EXISTS v_history AS
SELECT id, op_uuid, parent_id, last_child_id, kind, title, target_summary,
       source, state, undoable, item_count, total_bytes,
       created_at, finished_at, error_code, error_message
FROM operations;

-- Vault 占用统计：保留期 / 容量清理判定用。
CREATE VIEW IF NOT EXISTS v_vault_usage AS
SELECT volume_key,
       COUNT(*)            AS entry_count,
       COALESCE(SUM(size_bytes), 0) AS total_bytes
FROM vault_entries
WHERE state = 'active'
GROUP BY volume_key;

INSERT OR IGNORE INTO meta(key, value, updated_at)
VALUES ('current_op_id', NULL, 0),
       ('vault_retention_days', '30', 0),
       ('vault_capacity_bytes', '21474836480', 0),   -- 20 GiB
       ('hash_threshold_bytes', '67108864', 0);      -- 64 MiB

PRAGMA user_version = 1;

COMMIT;
