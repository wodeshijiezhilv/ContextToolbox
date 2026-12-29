// UndoTreeStore.cs
// 撤销树核心引擎：只允许 TransferDaemon 写入 undo_tree.db；支持预规划落库(write-ahead)、
// 清单幂等摄入、撤销/重做/分支跳转、冲突校验、崩溃恢复、Vault 清理与后台哈希补算。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace ContextToolbox
{
    internal class UndoTreeStore
    {
        readonly object _dbLock = new object();
        readonly object _suppressLock = new object();
        readonly Dictionary<string, long> _suppressedPaths = new Dictionary<string, long>(StringComparer.Ordinal);
        readonly Action<string> _log;
        long _undoableCacheTick;
        bool _undoableCacheVal;
        long _redoableCacheTick;
        bool _redoableCacheVal;

        public bool Available { get; private set; }
        public string ProbeError { get; private set; }
        public string SqliteVersion { get; private set; }

        public void InvalidateHookCaches()
        {
            _undoableCacheTick = 0;
            _redoableCacheTick = 0;
        }

        public void SuppressPath(string path, int durationMs)
        {
            if (string.IsNullOrEmpty(path)) return;
            string pk = FileFingerprint.PathKey(path);
            if (string.IsNullOrEmpty(pk)) return;
            long until = FileFingerprint.NowUnixMs() + Math.Max(1000, durationMs);
            lock (_suppressLock)
            {
                _suppressedPaths[pk] = until;
                if (_suppressedPaths.Count > 512)
                {
                    long now = FileFingerprint.NowUnixMs();
                    var expired = new List<string>();
                    foreach (var kv in _suppressedPaths)
                        if (kv.Value < now) expired.Add(kv.Key);
                    foreach (string k in expired) _suppressedPaths.Remove(k);
                }
            }
        }

        public bool IsPathSuppressed(string path)
        {
            string pk = FileFingerprint.PathKey(path);
            if (string.IsNullOrEmpty(pk)) return false;
            long now = FileFingerprint.NowUnixMs();
            lock (_suppressLock)
            {
                long until;
                if (_suppressedPaths.TryGetValue(pk, out until))
                {
                    if (until >= now) return true;
                    _suppressedPaths.Remove(pk);
                }
            }
            return false;
        }

        public bool HasUndoableNodeCached()
        {
            if (!Available) return false;
            long now = Environment.TickCount;
            if (unchecked(now - _undoableCacheTick) < 1500) return _undoableCacheVal;
            bool val = false;
            try
            {
                if (Monitor.TryEnter(_dbLock, 20))
                {
                    try
                    {
                        using (var db = SqliteDb.Open(UndoTreeSchema.DbPath, true))
                        {
                            long cnt = db.QueryScalarInt64(
                                "SELECT COUNT(1) FROM operations WHERE undoable = 1 AND state IN ('applied','partially_applied') " +
                                "AND id = CAST(COALESCE((SELECT value FROM meta WHERE key='current_op_id'),'0') AS INTEGER);");
                            val = cnt > 0;
                        }
                    }
                    finally { Monitor.Exit(_dbLock); }
                }
                else
                {
                    return _undoableCacheVal;
                }
            }
            catch { val = false; }
            _undoableCacheVal = val;
            _undoableCacheTick = now;
            return val;
        }

        public bool HasRedoableNodeCached()
        {
            if (!Available) return false;
            long now = Environment.TickCount;
            if (unchecked(now - _redoableCacheTick) < 1500) return _redoableCacheVal;
            bool val = false;
            try
            {
                if (Monitor.TryEnter(_dbLock, 20))
                {
                    try
                    {
                        using (var db = SqliteDb.Open(UndoTreeSchema.DbPath, true))
                        {
                            long? curOp = ReadMetaInt64(db, "current_op_id");
                            if (curOp.HasValue)
                            {
                                long cnt = db.QueryScalarInt64(string.Format(
                                    "SELECT COUNT(1) FROM operations c " +
                                    "JOIN operations p ON c.id = p.last_child_id " +
                                    "WHERE p.id = {0} AND c.state IN ('undone','partially_undone');", curOp.Value));
                                val = cnt > 0;
                            }
                            else
                            {
                                long cnt = db.QueryScalarInt64(
                                    "SELECT COUNT(1) FROM operations WHERE parent_id IS NULL AND state IN ('undone','partially_undone');");
                                val = cnt > 0;
                            }
                        }
                    }
                    finally { Monitor.Exit(_dbLock); }
                }
                else
                {
                    return _redoableCacheVal;
                }
            }
            catch { val = false; }
            _redoableCacheVal = val;
            _redoableCacheTick = now;
            return val;
        }

        public UndoTreeStore(Action<string> log)
        {
            _log = log;
        }

        void Log(string msg)
        {
            try { if (_log != null) _log("[UndoTree] " + msg); } catch { }
        }

        public bool Initialize()
        {
            var probe = SqliteDb.Probe();
            if (!probe.Available)
            {
                Available = false;
                ProbeError = probe.Error;
                SqliteVersion = probe.Version;
                Log("SQLite 探针不可用，已禁用撤销树：" + probe.Error);
                return false;
            }

            try
            {
                Directory.CreateDirectory(AppPaths.AppDataDir);
                Directory.CreateDirectory(UndoTreeSchema.PlansDir);
                Directory.CreateDirectory(UndoTreeSchema.InboxDir);

                using (var db = OpenRw())
                {
                    long ver = db.QueryScalarInt64("PRAGMA user_version;");
                    if (ver == 0)
                    {
                        db.Exec(UndoTreeSchema.InitSqlV1);
                        Log("已初始化 undo_tree.db schema v1（winsqlite3 " + probe.Version + "）");
                    }
                    else
                    {
                        // 确保每次打开均运行在 WAL + FULL 模式
                        db.Exec("PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL;");
                    }
                }

                Available = true;
                SqliteVersion = probe.Version;
                ProbeError = null;
                return true;
            }
            catch (Exception ex)
            {
                Available = false;
                ProbeError = ex.Message;
                Log("初始化 undo_tree.db 失败：" + ex.Message);
                return false;
            }
        }

        static SqliteDb OpenRw()
        {
            return SqliteDb.Open(UndoTreeSchema.DbPath, false);
        }

        // ---------------------------------------------------------------- 只读快照查询（供 UI 调用，也可在只读 WAL 下直接查）

        public static UndoTreeSnapshot LoadReadOnlySnapshot(string keyword, string stateFilter)
        {
            var snap = new UndoTreeSnapshot();
            var probe = SqliteDb.Probe();
            snap.SqliteVersion = probe.Version;
            if (!probe.Available)
            {
                snap.Available = false;
                snap.ProbeError = probe.Error;
                return snap;
            }
            if (!File.Exists(UndoTreeSchema.DbPath))
            {
                snap.Available = true;
                snap.VaultRetentionDays = 30;
                snap.VaultCapacityBytes = 21474836480L;
                return snap;
            }

            try
            {
                using (var db = SqliteDb.Open(UndoTreeSchema.DbPath, true))
                {
                    snap.Available = true;
                    snap.CurrentOpId = ReadMetaInt64(db, "current_op_id");
                    snap.VaultRetentionDays = ReadMetaInt64(db, "vault_retention_days") ?? 30;
                    snap.VaultCapacityBytes = ReadMetaInt64(db, "vault_capacity_bytes") ?? 21474836480L;

                    using (var st = db.Prepare("SELECT COALESCE(SUM(entry_count),0), COALESCE(SUM(total_bytes),0) FROM v_vault_usage;"))
                    {
                        if (st.Step())
                        {
                            snap.VaultEntryCount = st.GetInt64(0);
                            snap.VaultTotalBytes = st.GetInt64(1);
                        }
                    }

                    var all = QueryAllNodes(db);
                    var activeChain = new HashSet<long>();
                    var byId = new Dictionary<long, UndoOpNode>();
                    foreach (var n in all) byId[n.Id] = n;

                    long? cur = snap.CurrentOpId;
                    while (cur.HasValue && activeChain.Add(cur.Value))
                    {
                        UndoOpNode node;
                        if (!byId.TryGetValue(cur.Value, out node)) break;
                        cur = node.ParentId;
                    }

                    // 构造树状 DFS 顺序（按创建时间倒序展示分支，当前指针所在链明确标识）
                    var children = new Dictionary<long, List<UndoOpNode>>();
                    var roots = new List<UndoOpNode>();
                    foreach (var n in all)
                    {
                        if (n.ParentId.HasValue && byId.ContainsKey(n.ParentId.Value))
                        {
                            List<UndoOpNode> list;
                            if (!children.TryGetValue(n.ParentId.Value, out list))
                                children[n.ParentId.Value] = list = new List<UndoOpNode>();
                            list.Add(n);
                        }
                        else
                        {
                            roots.Add(n);
                        }
                    }
                    // 子节点最新优先，根最新优先
                    roots.Sort((a, b) => b.Id.CompareTo(a.Id));
                    foreach (var kv in children) kv.Value.Sort((a, b) => b.Id.CompareTo(a.Id));

                    var ordered = new List<UndoOpNode>();
                    foreach (var r in roots)
                        FlattenTree(r, 0, "", true, children, snap.CurrentOpId, activeChain, ordered);

                    string kw = (keyword ?? "").Trim();
                    string sf = (stateFilter ?? "").Trim().ToLowerInvariant();
                    foreach (var n in ordered)
                    {
                        if (!string.IsNullOrEmpty(kw))
                        {
                            bool match = (!string.IsNullOrEmpty(n.Title) && n.Title.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                                || (!string.IsNullOrEmpty(n.TargetSummary) && n.TargetSummary.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                                || (!string.IsNullOrEmpty(n.OpUuid) && n.OpUuid.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0);
                            if (!match) continue;
                        }
                        if (!string.IsNullOrEmpty(sf) && sf != "all")
                        {
                            if (sf == "applied" && n.State != "applied" && n.State != "partially_applied") continue;
                            if (sf == "undone" && n.State != "undone" && n.State != "partially_undone") continue;
                            if (sf == "attention" && n.State != "conflict" && n.State != "barrier" && n.State != "failed") continue;
                            if (sf == "expired" && n.State != "expired") continue;
                        }
                        snap.Nodes.Add(n);
                    }
                }
            }
            catch (Exception ex)
            {
                snap.Available = false;
                snap.ProbeError = ex.Message;
            }
            return snap;
        }

        public static List<UndoOpItem> LoadReadOnlyItems(long opId)
        {
            var list = new List<UndoOpItem>();
            if (!File.Exists(UndoTreeSchema.DbPath)) return list;
            using (var db = SqliteDb.Open(UndoTreeSchema.DbPath, true))
                return QueryItemsForOp(db, opId);
        }

        public static List<UndoOpEvent> LoadReadOnlyEvents(long opId)
        {
            var list = new List<UndoOpEvent>();
            if (!File.Exists(UndoTreeSchema.DbPath)) return list;
            using (var db = SqliteDb.Open(UndoTreeSchema.DbPath, true))
            using (var st = db.Prepare("SELECT id, op_id, item_id, ts, event, detail FROM op_events WHERE op_id = ? ORDER BY id DESC LIMIT 200;"))
            {
                st.BindInt64(1, opId);
                while (st.Step())
                {
                    list.Add(new UndoOpEvent
                    {
                        Id = st.GetInt64(0),
                        OpId = st.GetInt64(1),
                        ItemId = st.GetNullableInt64(2),
                        Ts = st.GetInt64(3),
                        Event = st.GetText(4),
                        Detail = st.GetText(5)
                    });
                }
            }
            return list;
        }

        static void FlattenTree(
            UndoOpNode node, int depth, string indent, bool isRoot,
            Dictionary<long, List<UndoOpNode>> children,
            long? currentOpId, HashSet<long> activeChain, List<UndoOpNode> outList)
        {
            node.TreeDepth = depth;
            node.TreePrefix = isRoot ? "" : indent;
            node.IsCurrent = currentOpId.HasValue && node.Id == currentOpId.Value;
            node.IsOnActiveChain = activeChain.Contains(node.Id);
            outList.Add(node);

            List<UndoOpNode> kids;
            if (!children.TryGetValue(node.Id, out kids)) return;
            for (int i = 0; i < kids.Count; i++)
            {
                bool last = (i == kids.Count - 1);
                string childPrefix = isRoot
                    ? (last ? "└─ " : "├─ ")
                    : (indent + (last ? "└─ " : "├─ "));
                FlattenTree(kids[i], depth + 1, childPrefix, false, children, currentOpId, activeChain, outList);
            }
        }

        // ---------------------------------------------------------------- Write-Ahead 规划与预备份（复制 / 移动）

        class PlannedSpec
        {
            public int Seq;
            public string Action;
            public bool IsDir;
            public string Src;
            public string Dst;
            public FileFingerprintInfo SrcFp;
            public FileFingerprintInfo DstBeforeFp;
        }

        public bool PlanAndPrepareLocalTransfer(
            List<string> sources,
            string destDir,
            bool isMove,
            string sourceTag,
            out string opUuid,
            out string planPath,
            out string outPath,
            out string error)
        {
            string localOpUuid = Guid.NewGuid().ToString("N");
            opUuid = localOpUuid;
            planPath = Path.Combine(UndoTreeSchema.PlansDir, "plan_" + localOpUuid + ".jsonl");
            outPath = Path.Combine(UndoTreeSchema.InboxDir, "out_" + localOpUuid + ".jsonl");
            error = null;

            if (!Available)
            {
                error = "撤销树数据库未就绪：" + ProbeError;
                return false;
            }

            string normDestDir = FileFingerprint.NormalizePath(destDir);
            if (string.IsNullOrEmpty(normDestDir) || !Directory.Exists(normDestDir))
            {
                error = "目标目录不存在：" + destDir;
                return false;
            }

            var specs = new List<PlannedSpec>();
            long totalBytes = 0;
            int seq = 0;

            foreach (string rawSrc in sources)
            {
                string src = FileFingerprint.NormalizePath(rawSrc);
                if (string.IsNullOrEmpty(src)) continue;

                if (File.Exists(src))
                {
                    string name = Path.GetFileName(src);
                    string dst = Path.Combine(normDestDir, name);
                    if (string.Equals(FileFingerprint.PathKey(src), FileFingerprint.PathKey(dst), StringComparison.Ordinal))
                    {
                        if (isMove) continue; // 剪切粘贴到原地视为无操作
                        dst = MakeCopyName(normDestDir, name);
                    }
                    var sFp = FileFingerprint.Capture(src);
                    var dFp = FileFingerprint.Capture(dst);
                    totalBytes += sFp.Size;
                    specs.Add(new PlannedSpec
                    {
                        Seq = ++seq,
                        Action = isMove ? "move" : "copy",
                        IsDir = false,
                        Src = src,
                        Dst = dst,
                        SrcFp = sFp,
                        DstBeforeFp = dFp
                    });
                }
                else if (Directory.Exists(src))
                {
                    string dirName = Path.GetFileName(src.TrimEnd('\\'));
                    string dstRoot = Path.Combine(normDestDir, dirName);
                    if (string.Equals(FileFingerprint.PathKey(src), FileFingerprint.PathKey(dstRoot), StringComparison.Ordinal))
                    {
                        if (isMove) continue;
                        dstRoot = MakeCopyDirName(normDestDir, dirName);
                    }
                    if (FileFingerprint.PathKey(dstRoot).StartsWith(FileFingerprint.PathKey(src) + @"\", StringComparison.Ordinal))
                    {
                        error = "不能把文件夹复制到自身内部：" + src;
                        return false;
                    }

                    // 同卷且目标目录尚不存在时的文件夹移动：单条原子目录移动（O(1)）
                    if (isMove && FileFingerprint.IsSameVolume(src, dstRoot) && !Directory.Exists(dstRoot) && !File.Exists(dstRoot))
                    {
                        var sFp = FileFingerprint.Capture(src);
                        specs.Add(new PlannedSpec
                        {
                            Seq = ++seq,
                            Action = "move",
                            IsDir = true,
                            Src = src,
                            Dst = dstRoot,
                            SrcFp = sFp,
                            DstBeforeFp = new FileFingerprintInfo()
                        });
                    }
                    else
                    {
                        ExpandDirectorySpecs(src, dstRoot, isMove, specs, ref seq, ref totalBytes);
                    }
                }
            }

            if (specs.Count == 0)
            {
                error = "没有需要执行的文件项。";
                return false;
            }

            string title = (isMove ? "移动 " : "复制 ")
                + (sources.Count == 1 ? Path.GetFileName(FileFingerprint.NormalizePath(sources[0])) : (sources.Count + " 项"));
            long nowMs = FileFingerprint.NowUnixMs();
            long opId = 0;
            var backupPairs = new List<KeyValuePair<string, string>>(); // orig -> vault
            var backupItemIds = new List<long>();

            lock (_dbLock)
            {
                long retentionDays = 30;
                using (var db = OpenRw())
                {
                    retentionDays = ReadMetaInt64(db, "vault_retention_days") ?? 30;
                    long expiresAt = nowMs + retentionDays * 86400000L;

                    db.RunInTransaction(() =>
                    {
                        long? curOp = ReadMetaInt64(db, "current_op_id");
                        opId = InsertOperation(db, localOpUuid, curOp, isMove ? "move" : "copy", title, normDestDir,
                            sourceTag ?? "context_menu", "planned", true, "FastCopyEngine", specs.Count, totalBytes, nowMs);

                        foreach (var sp in specs)
                        {
                            SuppressPath(sp.Src, 20000);
                            SuppressPath(sp.Dst, 20000);
                            long itemId = InsertItem(db, opId, sp.Seq, sp.Action, sp.IsDir, sp.Src, sp.Dst, sp.SrcFp, sp.DstBeforeFp, nowMs);
                            if (sp.DstBeforeFp != null && sp.DstBeforeFp.Exists && !sp.DstBeforeFp.IsDir
                                && (sp.Action == "copy" || sp.Action == "move"))
                            {
                                string vPath = VaultManager.BuildVaultPath(localOpUuid, sp.Seq, "before_image", sp.Dst);
                                InsertVaultEntry(db, opId, itemId, "before_image", vPath, sp.Dst,
                                    FileFingerprint.GetVolumeKey(vPath), sp.DstBeforeFp.Size, "reserved", nowMs, expiresAt);
                                backupPairs.Add(new KeyValuePair<string, string>(sp.Dst, vPath));
                                backupItemIds.Add(itemId);
                            }
                        }
                        InsertEvent(db, opId, null, nowMs, "planned", string.Format("预规划 {0} 项，需备份覆盖 {1} 项", specs.Count, backupPairs.Count));
                    });
                }

                // 在动文件之前，先把覆盖交集的旧目标移入 Vault
                var movedBackups = new List<KeyValuePair<string, string>>();
                try
                {
                    for (int i = 0; i < backupPairs.Count; i++)
                    {
                        var kv = backupPairs[i];
                        VaultManager.MoveToVault(kv.Key, kv.Value);
                        movedBackups.Add(kv);
                    }
                    if (backupItemIds.Count > 0)
                    {
                        using (var db = OpenRw())
                        {
                            db.RunInTransaction(() =>
                            {
                                long ts = FileFingerprint.NowUnixMs();
                                foreach (long iid in backupItemIds)
                                    UpdateVaultState(db, iid, "before_image", "active", ts);
                                InsertEvent(db, opId, null, ts, "vault_prebackup", "已完成 " + backupItemIds.Count + " 个覆盖前备份");
                            });
                        }
                    }
                }
                catch (Exception ex)
                {
                    // 预备份失败：回滚已移入 Vault 的文件，整单取消
                    for (int i = movedBackups.Count - 1; i >= 0; i--)
                    {
                        try { VaultManager.RestoreFromVault(movedBackups[i].Value, movedBackups[i].Key, false); } catch { }
                    }
                    try
                    {
                        using (var db = OpenRw())
                        {
                            db.RunInTransaction(() =>
                            {
                                long ts = FileFingerprint.NowUnixMs();
                                db.Exec(string.Format("UPDATE operations SET state='cancelled', updated_at={0}, error_message='预备份失败' WHERE id={1};", ts, opId));
                                db.Exec(string.Format("UPDATE vault_entries SET state='restored', updated_at={0} WHERE op_id={1};", ts, opId));
                                InsertEvent(db, opId, null, ts, "cancelled", "预备份失败：" + ex.Message);
                            });
                        }
                    }
                    catch { }
                    error = "覆盖前备份旧文件失败（已回滚，原文件未受影响）：" + ex.Message;
                    return false;
                }
            }

            // 写出引擎执行清单 JSONL（UTF-8 无 BOM）
            var sb = new StringBuilder();
            foreach (var sp in specs)
            {
                sb.AppendLine(JsonLineCodec.Serialize(new PlanItemDto
                {
                    Type = "plan_item",
                    OpUuid = opUuid,
                    Seq = sp.Seq,
                    Action = sp.Action,
                    IsDir = sp.IsDir ? 1 : 0,
                    Src = sp.Src,
                    Dst = sp.Dst
                }));
            }
            File.WriteAllText(planPath, sb.ToString(), new UTF8Encoding(false));
            return true;
        }

        static void ExpandDirectorySpecs(string srcRoot, string dstRoot, bool isMove, List<PlannedSpec> specs, ref int seq, ref long totalBytes)
        {
            var rmdirQueue = new List<string>();
            var stack = new Stack<KeyValuePair<string, string>>();
            stack.Push(new KeyValuePair<string, string>(srcRoot, dstRoot));

            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                string curSrc = cur.Key;
                string curDst = cur.Value;
                var curSrcFp = FileFingerprint.Capture(curSrc);
                if (curSrcFp.IsReparsePoint) continue;

                if (!Directory.Exists(curDst))
                {
                    specs.Add(new PlannedSpec
                    {
                        Seq = ++seq,
                        Action = "mkdir",
                        IsDir = true,
                        Src = curSrc,
                        Dst = curDst,
                        SrcFp = curSrcFp,
                        DstBeforeFp = new FileFingerprintInfo()
                    });
                }

                try
                {
                    foreach (string file in Directory.GetFiles(curSrc))
                    {
                        var sFp = FileFingerprint.Capture(file);
                        if (sFp.IsReparsePoint) continue;
                        string dstFile = Path.Combine(curDst, Path.GetFileName(file));
                        var dFp = FileFingerprint.Capture(dstFile);
                        totalBytes += sFp.Size;
                        specs.Add(new PlannedSpec
                        {
                            Seq = ++seq,
                            Action = isMove ? "move" : "copy",
                            IsDir = false,
                            Src = file,
                            Dst = dstFile,
                            SrcFp = sFp,
                            DstBeforeFp = dFp
                        });
                    }
                }
                catch { }

                try
                {
                    var subs = Directory.GetDirectories(curSrc);
                    for (int i = subs.Length - 1; i >= 0; i--)
                    {
                        string sub = subs[i];
                        stack.Push(new KeyValuePair<string, string>(sub, Path.Combine(curDst, Path.GetFileName(sub))));
                    }
                }
                catch { }

                if (isMove) rmdirQueue.Add(curSrc);
            }

            // 移动目录时，子目录先删、父目录后删（逆序）
            for (int i = rmdirQueue.Count - 1; i >= 0; i--)
            {
                string d = rmdirQueue[i];
                specs.Add(new PlannedSpec
                {
                    Seq = ++seq,
                    Action = "rmdir",
                    IsDir = true,
                    Src = d,
                    Dst = d,
                    SrcFp = FileFingerprint.Capture(d),
                    DstBeforeFp = new FileFingerprintInfo()
                });
            }
        }

        static string MakeCopyName(string dir, string fileName)
        {
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            string cand = Path.Combine(dir, stem + " - 副本" + ext);
            int idx = 2;
            while (File.Exists(cand) || Directory.Exists(cand))
                cand = Path.Combine(dir, string.Format("{0} - 副本 ({1}){2}", stem, idx++, ext));
            return cand;
        }

        static string MakeCopyDirName(string dir, string dirName)
        {
            string cand = Path.Combine(dir, dirName + " - 副本");
            int idx = 2;
            while (File.Exists(cand) || Directory.Exists(cand))
                cand = Path.Combine(dir, string.Format("{0} - 副本 ({1})", dirName, idx++));
            return cand;
        }

        public void MarkOperationRunning(string opUuid, int pid, long startedAtMs)
        {
            if (!Available || string.IsNullOrEmpty(opUuid)) return;
            lock (_dbLock)
            {
                using (var db = OpenRw())
                {
                    db.RunInTransaction(() =>
                    {
                        long now = FileFingerprint.NowUnixMs();
                        using (var st = db.Prepare("UPDATE operations SET state='running', engine_pid=?, engine_started_at=?, started_at=COALESCE(started_at,?), updated_at=? WHERE op_uuid=? AND state='planned';"))
                        {
                            st.BindInt(1, pid);
                            st.BindInt64(2, startedAtMs);
                            st.BindInt64(3, now);
                            st.BindInt64(4, now);
                            st.BindText(5, opUuid);
                            st.ExecuteNonQuery();
                        }
                    });
                }
            }
        }

        // ---------------------------------------------------------------- 清单摄入（幂等）

        public UndoExecResult IngestManifest(string opUuid, string manifestPath)
        {
            if (!Available) return new UndoExecResult { Message = "撤销树未启用" };
            if (string.IsNullOrEmpty(manifestPath) || !File.Exists(manifestPath))
                return new UndoExecResult { Message = "结果清单不存在：" + manifestPath };

            var lines = new List<ManifestLineDto>();
            foreach (string raw in File.ReadAllLines(manifestPath, Encoding.UTF8))
            {
                string t = (raw ?? "").Trim();
                if (string.IsNullOrEmpty(t)) continue;
                var dto = JsonLineCodec.Deserialize<ManifestLineDto>(t);
                if (dto != null)
                {
                    if (string.IsNullOrEmpty(opUuid) && !string.IsNullOrEmpty(dto.OpUuid)) opUuid = dto.OpUuid;
                    lines.Add(dto);
                }
            }
            if (string.IsNullOrEmpty(opUuid))
                return new UndoExecResult { Message = "清单缺少 op_uuid" };

            string sha = "";
            try { sha = FileFingerprint.ComputeSha256(manifestPath); } catch { }

            lock (_dbLock)
            {
                using (var db = OpenRw())
                {
                    using (var chk = db.Prepare("SELECT result FROM manifest_ingests WHERE op_uuid=?;"))
                    {
                        chk.BindText(1, opUuid);
                        if (chk.Step())
                            return new UndoExecResult { Success = true, Message = "清单已幂等摄入" };
                    }

                    var op = QueryNodeByUuid(db, opUuid);
                    if (op == null)
                        return new UndoExecResult { Message = "未找到对应操作节点：" + opUuid };

                    var items = QueryItemsForOp(db, op.Id);
                    var itemBySeq = new Dictionary<int, UndoOpItem>();
                    foreach (var it in items) itemBySeq[it.Seq] = it;

                    long hashThreshold = ReadMetaInt64(db, "hash_threshold_bytes") ?? 67108864L;
                    int doneCount = 0, failCount = 0;
                    var itemResults = new Dictionary<int, ManifestLineDto>();
                    ManifestLineDto endDto = null;

                    foreach (var l in lines)
                    {
                        if (l.Type == "item") itemResults[l.Seq] = l;
                        else if (l.Type == "end") endDto = l;
                    }

                    db.RunInTransaction(() =>
                    {
                        long now = FileFingerprint.NowUnixMs();
                        foreach (var it in items)
                        {
                            ManifestLineDto r;
                            itemResults.TryGetValue(it.Seq, out r);
                            string st = r != null ? (r.Status ?? "failed") : "failed";

                            if (st == "done")
                            {
                                doneCount++;
                                FileFingerprintInfo afterFp = null;
                                if (it.Action != "rmdir" && it.Action != "delete" && !string.IsNullOrEmpty(it.DstPath))
                                    afterFp = FileFingerprint.Capture(it.DstPath);

                                string hState = (!it.IsDir && afterFp != null && afterFp.Exists && afterFp.Size > 0 && afterFp.Size < hashThreshold)
                                    ? "pending" : "none";

                                UpdateItemAfterForward(db, it.Id, "done", afterFp, hState, null, null, now);
                            }
                            else if (st == "skipped")
                            {
                                UpdateItemAfterForward(db, it.Id, "skipped", null, "none", r != null ? r.ErrorCode : null, r != null ? r.ErrorMessage : null, now);
                                RestoreFailedItemBackupIfAny(db, it, now);
                            }
                            else
                            {
                                failCount++;
                                UpdateItemAfterForward(db, it.Id, "failed", null, "none",
                                    r != null ? r.ErrorCode : "not_reported",
                                    r != null ? r.ErrorMessage : "引擎未回报该项结果", now);
                                RestoreFailedItemBackupIfAny(db, it, now);
                            }
                        }

                        string opState;
                        string ingestRes;
                        if (doneCount == items.Count && items.Count > 0)
                        {
                            opState = "applied";
                            ingestRes = "applied";
                        }
                        else if (doneCount > 0)
                        {
                            opState = "partially_applied";
                            ingestRes = "partial";
                        }
                        else
                        {
                            opState = "failed";
                            ingestRes = "failed";
                        }

                        bool canUndo = (opState == "applied" || opState == "partially_applied");
                        using (var up = db.Prepare("UPDATE operations SET state=?, undoable=?, finished_at=?, updated_at=?, error_code=?, error_message=? WHERE id=?;"))
                        {
                            up.BindText(1, opState);
                            up.BindInt(2, canUndo ? 1 : 0);
                            up.BindInt64(3, now);
                            up.BindInt64(4, now);
                            if (endDto != null && endDto.ExitCode != 0) up.BindText(5, "exit_" + endDto.ExitCode);
                            else up.BindNull(5);
                            up.BindText(6, failCount > 0 ? string.Format("{0} 项成功，{1} 项失败", doneCount, failCount) : null);
                            up.BindInt64(7, op.Id);
                            up.ExecuteNonQuery();
                        }

                        if (canUndo)
                        {
                            SetMeta(db, "current_op_id", op.Id.ToString(), now);
                            if (op.ParentId.HasValue)
                                SetParentLastChild(db, op.ParentId.Value, op.Id, now);
                        }

                        using (var mi = db.Prepare("INSERT INTO manifest_ingests(op_uuid, manifest_path, manifest_sha256, result, ingested_at) VALUES(?,?,?,?,?);"))
                        {
                            mi.BindText(1, opUuid);
                            mi.BindText(2, manifestPath);
                            mi.BindText(3, sha);
                            mi.BindText(4, ingestRes);
                            mi.BindInt64(5, now);
                            mi.ExecuteNonQuery();
                        }

                        InsertEvent(db, op.Id, null, now, "manifest_ingested",
                            string.Format("result={0}, done={1}, failed={2}", ingestRes, doneCount, failCount));
                    });

                    // 清理临时计划文件，保留已入库记录
                    string planFile = Path.Combine(UndoTreeSchema.PlansDir, "plan_" + opUuid + ".jsonl");
                    try { if (File.Exists(planFile)) File.Delete(planFile); } catch { }
                    try { if (File.Exists(manifestPath)) File.Delete(manifestPath); } catch { }
                    InvalidateHookCaches();

                    return new UndoExecResult
                    {
                        Success = doneCount > 0,
                        AffectedItems = doneCount,
                        Message = string.Format("已完成 {0} 项" + (failCount > 0 ? "（失败 {1} 项）" : ""), doneCount, failCount)
                    };
                }
            }
        }

        public void IngestInboxManifests()
        {
            if (!Available || !Directory.Exists(UndoTreeSchema.InboxDir)) return;
            foreach (string f in Directory.GetFiles(UndoTreeSchema.InboxDir, "out_*.jsonl"))
            {
                try { IngestManifest(null, f); } catch { }
            }
        }

        static void RestoreFailedItemBackupIfAny(SqliteDb db, UndoOpItem it, long now)
        {
            if (!string.IsNullOrEmpty(it.BeforeVaultPath) && it.BeforeVaultState == "active" && File.Exists(it.BeforeVaultPath))
            {
                try
                {
                    VaultManager.RestoreFromVault(it.BeforeVaultPath, it.DstPath, true);
                    UpdateVaultState(db, it.Id, "before_image", "restored", now);
                }
                catch { }
            }
        }

        // ---------------------------------------------------------------- 原生删除入 Vault / 重命名（完整撤销树节点）

        public UndoExecResult ExecuteDeleteToVault(List<string> targets, string sourceTag)
        {
            if (!Available) return new UndoExecResult { Message = "撤销树未就绪" };
            var alive = new List<string>();
            foreach (string t in targets)
            {
                string norm = FileFingerprint.NormalizePath(t);
                if (File.Exists(norm) || Directory.Exists(norm)) alive.Add(norm);
            }
            if (alive.Count == 0) return new UndoExecResult { Message = "目标不存在" };

            string opUuid = Guid.NewGuid().ToString("N");
            string title = "删除 " + (alive.Count == 1 ? Path.GetFileName(alive[0]) : (alive.Count + " 项"));
            long now = FileFingerprint.NowUnixMs();
            long opId = 0;

            lock (_dbLock)
            {
                using (var db = OpenRw())
                {
                    long retentionDays = ReadMetaInt64(db, "vault_retention_days") ?? 30;
                    long expiresAt = now + retentionDays * 86400000L;
                    var fps = new List<FileFingerprintInfo>();
                    long totalBytes = 0;
                    foreach (string p in alive)
                    {
                        var fp = FileFingerprint.Capture(p);
                        fps.Add(fp);
                        totalBytes += fp.Size;
                    }

                    db.RunInTransaction(() =>
                    {
                        long? curOp = ReadMetaInt64(db, "current_op_id");
                        opId = InsertOperation(db, opUuid, curOp, "delete", title, alive[0],
                            sourceTag ?? "context_menu", "running", true, "VaultEngine", alive.Count, totalBytes, now);

                        for (int i = 0; i < alive.Count; i++)
                        {
                            long itemId = InsertItem(db, opId, i + 1, "delete", fps[i].IsDir, alive[i], null, fps[i], null, now);
                            string vPath = VaultManager.BuildVaultPath(opUuid, i + 1, "before_image", alive[i]);
                            InsertVaultEntry(db, opId, itemId, "before_image", vPath, alive[i],
                                FileFingerprint.GetVolumeKey(vPath), fps[i].Size, "reserved", now, expiresAt);
                        }
                    });

                    var items = QueryItemsForOp(db, opId);
                    int ok = 0, fail = 0;
                    string lastErr = null;
                    db.RunInTransaction(() =>
                    {
                        long ts = FileFingerprint.NowUnixMs();
                        foreach (var it in items)
                        {
                            try
                            {
                                SuppressPath(it.SrcPath, 10000);
                                VaultManager.MoveToVault(it.SrcPath, it.BeforeVaultPath);
                                UpdateVaultState(db, it.Id, "before_image", "active", ts);
                                UpdateItemAfterForward(db, it.Id, "done", null, "none", null, null, ts);
                                ok++;
                            }
                            catch (Exception ex)
                            {
                                fail++;
                                lastErr = ex.Message;
                                UpdateItemAfterForward(db, it.Id, "failed", null, "none", "delete_err", ex.Message, ts);
                            }
                        }

                        string st = ok == items.Count ? "applied" : (ok > 0 ? "partially_applied" : "failed");
                        using (var up = db.Prepare("UPDATE operations SET state=?, undoable=?, finished_at=?, updated_at=?, error_message=? WHERE id=?;"))
                        {
                            up.BindText(1, st);
                            up.BindInt(2, ok > 0 ? 1 : 0);
                            up.BindInt64(3, ts);
                            up.BindInt64(4, ts);
                            up.BindText(5, lastErr);
                            up.BindInt64(6, opId);
                            up.ExecuteNonQuery();
                        }
                        if (ok > 0)
                        {
                            long? curOp = ReadMetaInt64(db, "current_op_id");
                            SetMeta(db, "current_op_id", opId.ToString(), ts);
                            if (curOp.HasValue) SetParentLastChild(db, curOp.Value, opId, ts);
                        }
                        InsertEvent(db, opId, null, ts, "delete_to_vault", string.Format("done={0}, fail={1}", ok, fail));
                    });
                    InvalidateHookCaches();

                    return new UndoExecResult
                    {
                        Success = ok > 0,
                        AffectedItems = ok,
                        Message = fail == 0 ? ("已安全移入撤销 Vault（共 " + ok + " 项）") : string.Format("移入 Vault {0} 项成功，{1} 项失败：{2}", ok, fail, lastErr)
                    };
                }
            }
        }

        // ---------------------------------------------------------------- 撤销 / 重做 / 分支跳转（含冲突校验）

        public UndoExecResult UndoCurrent(ConflictResolutionMode mode)
        {
            return UndoCurrent(mode, null);
        }

        public UndoExecResult UndoCurrent(ConflictResolutionMode mode, string relocateDir)
        {
            if (!Available) return new UndoExecResult { Message = "撤销树未就绪" };
            lock (_dbLock)
            {
                using (var db = OpenRw())
                {
                    long? curOp = ReadMetaInt64(db, "current_op_id");
                    if (!curOp.HasValue)
                        return new UndoExecResult { Message = "已经位于撤销树起点，没有可撤销的操作。" };

                    var node = QueryNodeById(db, curOp.Value);
                    if (node == null) return new UndoExecResult { Message = "当前指针节点不存在。" };
                    if (node.Kind == "barrier" || node.State == "barrier" || node.State == "expired" || !node.Undoable)
                        return new UndoExecResult { Message = string.Format("节点 #{0}（{1}）不可撤销：{2}", node.Id, node.State, node.Title) };

                    var res = UndoSingleNode(db, node, mode, relocateDir);
                    InvalidateHookCaches();
                    return res;
                }
            }
        }

        public UndoExecResult RedoNext(ConflictResolutionMode mode)
        {
            return RedoNext(mode, null);
        }

        public UndoExecResult RedoNext(ConflictResolutionMode mode, string relocateDir)
        {
            if (!Available) return new UndoExecResult { Message = "撤销树未就绪" };
            lock (_dbLock)
            {
                using (var db = OpenRw())
                {
                    long? curOp = ReadMetaInt64(db, "current_op_id");
                    long? nextId = null;
                    if (curOp.HasValue)
                    {
                        var curNode = QueryNodeById(db, curOp.Value);
                        if (curNode != null) nextId = curNode.LastChildId;
                    }
                    else
                    {
                        using (var st = db.Prepare("SELECT id FROM operations WHERE parent_id IS NULL AND state IN ('undone','partially_undone') ORDER BY updated_at DESC LIMIT 1;"))
                        {
                            if (st.Step()) nextId = st.GetInt64(0);
                        }
                    }

                    if (!nextId.HasValue)
                        return new UndoExecResult { Message = "当前没有可重做的分支操作。" };

                    var target = QueryNodeById(db, nextId.Value);
                    if (target == null || target.State == "expired" || target.State == "barrier")
                        return new UndoExecResult { Message = "目标重做节点不可用或已过期。" };

                    var res = RedoSingleNode(db, target, mode, relocateDir);
                    InvalidateHookCaches();
                    return res;
                }
            }
        }

        public UndoExecResult JumpToNode(long targetOpId, ConflictResolutionMode mode)
        {
            return JumpToNode(targetOpId, mode, null);
        }

        public UndoExecResult JumpToNode(long targetOpId, ConflictResolutionMode mode, string relocateDir)
        {
            if (!Available) return new UndoExecResult { Message = "撤销树未就绪" };
            lock (_dbLock)
            {
                using (var db = OpenRw())
                {
                    long? curOpId = ReadMetaInt64(db, "current_op_id");
                    if (curOpId.HasValue && curOpId.Value == targetOpId)
                        return new UndoExecResult { Success = true, Message = "当前已位于该节点。" };

                    var targetNode = QueryNodeById(db, targetOpId);
                    if (targetNode == null)
                        return new UndoExecResult { Message = "目标节点不存在。" };
                    if (targetNode.State == "barrier" || targetNode.State == "expired" || targetNode.State == "legacy" || targetNode.State == "failed" || targetNode.State == "cancelled")
                        return new UndoExecResult { Message = string.Format("目标节点状态为 {0}，不允许跳转。", targetNode.State) };

                    var targetAnc = GetAncestorChainRootToNode(db, targetOpId); // root -> ... -> target
                    var curAnc = curOpId.HasValue ? GetAncestorChainRootToNode(db, curOpId.Value) : new List<UndoOpNode>();

                    int lcaLen = 0;
                    int minLen = Math.Min(curAnc.Count, targetAnc.Count);
                    while (lcaLen < minLen && curAnc[lcaLen].Id == targetAnc[lcaLen].Id) lcaLen++;

                    // 预校验整条穿越路径不得经过 barrier/expired/non-undoable
                    for (int i = curAnc.Count - 1; i >= lcaLen; i--)
                    {
                        var n = curAnc[i];
                        if (n.Kind == "barrier" || n.State == "barrier" || n.State == "expired" || !n.Undoable)
                            return new UndoExecResult { Message = string.Format("跳转路径在撤销节点 #{0}（{1}）处受阻，已中止且未改动文件。", n.Id, n.Title) };
                    }
                    for (int i = lcaLen; i < targetAnc.Count; i++)
                    {
                        var n = targetAnc[i];
                        if (n.Kind == "barrier" || n.State == "barrier" || n.State == "expired" || !n.Undoable)
                            return new UndoExecResult { Message = string.Format("跳转路径在重做节点 #{0}（{1}）处受阻，已中止且未改动文件。", n.Id, n.Title) };
                    }

                    int steps = 0;
                    for (int i = curAnc.Count - 1; i >= lcaLen; i--)
                    {
                        var r = UndoSingleNode(db, curAnc[i], mode, relocateDir);
                        if (!r.Success) return r;
                        steps++;
                    }
                    for (int i = lcaLen; i < targetAnc.Count; i++)
                    {
                        var r = RedoSingleNode(db, targetAnc[i], mode, relocateDir);
                        if (!r.Success) return r;
                        steps++;
                    }
                    InvalidateHookCaches();

                    return new UndoExecResult
                    {
                        Success = true,
                        AffectedItems = steps,
                        Message = string.Format("已跳转至节点 #{0}（{1}），共执行 {2} 层树切换。", targetNode.Id, targetNode.Title, steps)
                    };
                }
            }
        }

        UndoExecResult UndoSingleNode(SqliteDb db, UndoOpNode node, ConflictResolutionMode mode, string relocateDir)
        {
            var items = QueryItemsForOp(db, node.Id);
            items.Sort((a, b) => b.Seq.CompareTo(a.Seq)); // 逆序

            var toUndo = new List<UndoOpItem>();
            foreach (var it in items)
            {
                if (it.State == "done" || it.State == "conflict") toUndo.Add(it);
            }

            if (mode == ConflictResolutionMode.Strict)
            {
                foreach (var it in toUndo)
                {
                    string reason = CheckUndoItemConflict(it, toUndo);
                    if (!string.IsNullOrEmpty(reason))
                    {
                        MarkConflict(db, node.Id, it.Id, "undo_conflict", reason);
                        return new UndoExecResult
                        {
                            HasConflict = true,
                            ConflictOpId = node.Id,
                            ConflictItemId = it.Id,
                            ConflictReason = reason,
                            Message = string.Format("撤销冲突（#{0} {1}）：{2}", node.Id, Path.GetFileName(it.DstPath ?? it.SrcPath ?? ""), reason)
                        };
                    }
                }
            }

            long now = FileFingerprint.NowUnixMs();
            long retentionDays = ReadMetaInt64(db, "vault_retention_days") ?? 30;
            long expiresAt = now + retentionDays * 86400000L;

            db.Exec(string.Format("UPDATE operations SET state='undoing', updated_at={0} WHERE id={1};", now, node.Id));

            int undoneCount = 0;
            int skippedOrConflict = 0;
            string lastErr = null;

            db.RunInTransaction(() =>
            {
                long ts = FileFingerprint.NowUnixMs();
                foreach (var it in toUndo)
                {
                    SuppressPath(it.SrcPath, 10000);
                    SuppressPath(it.DstPath, 10000);

                    if (mode == ConflictResolutionMode.SkipConflicts)
                    {
                        string reason = CheckUndoItemConflict(it, toUndo);
                        if (!string.IsNullOrEmpty(reason))
                        {
                            skippedOrConflict++;
                            UpdateItemStateOnly(db, it.Id, "skipped", "conflict_skipped", reason, ts);
                            continue;
                        }
                    }

                    try
                    {
                        if (mode == ConflictResolutionMode.Relocate && !string.IsNullOrEmpty(relocateDir))
                        {
                            string conflictReason = CheckUndoItemConflict(it, toUndo);
                            if (!string.IsNullOrEmpty(conflictReason))
                            {
                                string savedTo = ExecuteUndoItemRelocate(db, node, it, relocateDir, ts, expiresAt);
                                UpdateItemStateOnly(db, it.Id, "undone", "relocated", savedTo, ts);
                                InsertEvent(db, node.Id, it.Id, ts, "relocate", "冲突转存至：" + savedTo);
                                undoneCount++;
                                continue;
                            }
                        }

                        ExecuteUndoItemFs(db, node, it, mode == ConflictResolutionMode.Force, ts, expiresAt);
                        UpdateItemStateOnly(db, it.Id, "undone", null, null, ts);
                        undoneCount++;
                    }
                    catch (Exception ex)
                    {
                        skippedOrConflict++;
                        lastErr = ex.Message;
                        UpdateItemStateOnly(db, it.Id, "conflict", "undo_exec_err", ex.Message, ts);
                        InsertEvent(db, node.Id, it.Id, ts, "undo_item_error", ex.Message);
                    }
                }

                string newState = skippedOrConflict == 0 ? "undone" : (undoneCount > 0 ? "partially_undone" : "conflict");
                using (var up = db.Prepare("UPDATE operations SET state=?, updated_at=?, error_message=? WHERE id=?;"))
                {
                    up.BindText(1, newState);
                    up.BindInt64(2, ts);
                    up.BindText(3, lastErr);
                    up.BindInt64(4, node.Id);
                    up.ExecuteNonQuery();
                }

                if (newState == "undone" || newState == "partially_undone")
                {
                    SetMeta(db, "current_op_id", node.ParentId.HasValue ? node.ParentId.Value.ToString() : null, ts);
                }
                InsertEvent(db, node.Id, null, ts, "undo_" + newState, string.Format("undone={0}, skip_or_err={1}", undoneCount, skippedOrConflict));
            });

            return new UndoExecResult
            {
                Success = undoneCount > 0 || toUndo.Count == 0,
                HasConflict = skippedOrConflict > 0 && undoneCount == 0,
                ConflictOpId = skippedOrConflict > 0 ? node.Id : (long?)null,
                ConflictReason = lastErr,
                AffectedItems = undoneCount,
                Message = skippedOrConflict == 0
                    ? (mode == ConflictResolutionMode.Relocate ? string.Format("✔ 已撤销 #{0}（冲突项已转存至：{1}）", node.Id, relocateDir) : string.Format("✔ 已撤销 #{0}（{1}）", node.Id, node.Title))
                    : string.Format("部分撤销 #{0}：成功 {1} 项，跳过/冲突 {2} 项", node.Id, undoneCount, skippedOrConflict)
            };
        }

        UndoExecResult RedoSingleNode(SqliteDb db, UndoOpNode node, ConflictResolutionMode mode, string relocateDir)
        {
            var items = QueryItemsForOp(db, node.Id);
            items.Sort((a, b) => a.Seq.CompareTo(b.Seq)); // 正序

            var toRedo = new List<UndoOpItem>();
            foreach (var it in items)
            {
                if (it.State == "undone" || it.State == "conflict") toRedo.Add(it);
            }

            if (mode == ConflictResolutionMode.Strict)
            {
                foreach (var it in toRedo)
                {
                    string reason = CheckRedoItemConflict(it);
                    if (!string.IsNullOrEmpty(reason))
                    {
                        MarkConflict(db, node.Id, it.Id, "redo_conflict", reason);
                        return new UndoExecResult
                        {
                            HasConflict = true,
                            ConflictOpId = node.Id,
                            ConflictItemId = it.Id,
                            ConflictReason = reason,
                            Message = string.Format("重做冲突（#{0} {1}）：{2}", node.Id, Path.GetFileName(it.DstPath ?? it.SrcPath ?? ""), reason)
                        };
                    }
                }
            }

            long now = FileFingerprint.NowUnixMs();
            db.Exec(string.Format("UPDATE operations SET state='redoing', updated_at={0} WHERE id={1};", now, node.Id));

            int redoneCount = 0;
            int skippedOrConflict = 0;
            string lastErr = null;

            db.RunInTransaction(() =>
            {
                long ts = FileFingerprint.NowUnixMs();
                foreach (var it in toRedo)
                {
                    SuppressPath(it.SrcPath, 10000);
                    SuppressPath(it.DstPath, 10000);

                    if (mode == ConflictResolutionMode.SkipConflicts)
                    {
                        string reason = CheckRedoItemConflict(it);
                        if (!string.IsNullOrEmpty(reason))
                        {
                            skippedOrConflict++;
                            UpdateItemStateOnly(db, it.Id, "skipped", "conflict_skipped", reason, ts);
                            continue;
                        }
                    }

                    try
                    {
                        if (mode == ConflictResolutionMode.Relocate && !string.IsNullOrEmpty(relocateDir))
                        {
                            string conflictReason = CheckRedoItemConflict(it);
                            if (!string.IsNullOrEmpty(conflictReason))
                            {
                                string savedTo = ExecuteRedoItemRelocate(db, it, relocateDir, ts);
                                UpdateItemStateOnly(db, it.Id, "done", "relocated", savedTo, ts);
                                InsertEvent(db, node.Id, it.Id, ts, "relocate", "重做冲突转存至：" + savedTo);
                                redoneCount++;
                                continue;
                            }
                        }

                        ExecuteRedoItemFs(db, it, mode == ConflictResolutionMode.Force, ts);
                        UpdateItemStateOnly(db, it.Id, "done", null, null, ts);
                        redoneCount++;
                    }
                    catch (Exception ex)
                    {
                        skippedOrConflict++;
                        lastErr = ex.Message;
                        UpdateItemStateOnly(db, it.Id, "conflict", "redo_exec_err", ex.Message, ts);
                        InsertEvent(db, node.Id, it.Id, ts, "redo_item_error", ex.Message);
                    }
                }

                string newState = skippedOrConflict == 0 ? "applied" : (redoneCount > 0 ? "partially_applied" : "conflict");
                using (var up = db.Prepare("UPDATE operations SET state=?, updated_at=?, error_message=? WHERE id=?;"))
                {
                    up.BindText(1, newState);
                    up.BindInt64(2, ts);
                    up.BindText(3, lastErr);
                    up.BindInt64(4, node.Id);
                    up.ExecuteNonQuery();
                }

                if (newState == "applied" || newState == "partially_applied")
                {
                    SetMeta(db, "current_op_id", node.Id.ToString(), ts);
                    if (node.ParentId.HasValue) SetParentLastChild(db, node.ParentId.Value, node.Id, ts);
                }
                InsertEvent(db, node.Id, null, ts, "redo_" + newState, string.Format("redone={0}, skip_or_err={1}", redoneCount, skippedOrConflict));
            });

            return new UndoExecResult
            {
                Success = redoneCount > 0 || toRedo.Count == 0,
                HasConflict = skippedOrConflict > 0 && redoneCount == 0,
                ConflictOpId = skippedOrConflict > 0 ? node.Id : (long?)null,
                ConflictReason = lastErr,
                AffectedItems = redoneCount,
                Message = skippedOrConflict == 0
                    ? (mode == ConflictResolutionMode.Relocate ? string.Format("✔ 已重做 #{0}（冲突项已转存至：{1}）", node.Id, relocateDir) : string.Format("✔ 已重做 #{0}（{1}）", node.Id, node.Title))
                    : string.Format("部分重做 #{0}：成功 {1} 项，跳过/冲突 {2} 项", node.Id, redoneCount, skippedOrConflict)
            };
        }

        string CheckUndoItemConflict(UndoOpItem it, List<UndoOpItem> batchItems)
        {
            if (it.Action == "copy" || it.Action == "move" || it.Action == "rename")
            {
                var curDst = FileFingerprint.Capture(it.DstPath);
                if (!curDst.Exists) return "目标文件已不存在：" + it.DstPath;
                if (!FileFingerprint.Matches(curDst, it.IsDir, it.DstAfterVolume, it.DstAfterFileId, it.DstAfterSize, it.DstAfterMtimeUtc))
                    return "目标文件在操作后被外部修改过：" + it.DstPath;

                if (!string.IsNullOrEmpty(it.HashDstAfter) && !it.IsDir)
                {
                    try
                    {
                        string actualHash = FileFingerprint.ComputeSha256(it.DstPath);
                        if (!string.Equals(actualHash, it.HashDstAfter, StringComparison.OrdinalIgnoreCase))
                            return "目标文件内容哈希与记录不一致：" + it.DstPath;
                    }
                    catch { }
                }

                if ((it.Action == "move" || it.Action == "rename")
                    && !string.Equals(it.SrcPathKey, it.DstPathKey, StringComparison.Ordinal))
                {
                    if (File.Exists(it.SrcPath) || Directory.Exists(it.SrcPath))
                        return "原位置已被新文件占用：" + it.SrcPath;
                }

                if (it.DstBeforeExists)
                {
                    if (string.IsNullOrEmpty(it.BeforeVaultPath) || (!File.Exists(it.BeforeVaultPath) && !Directory.Exists(it.BeforeVaultPath)))
                        return "Vault 覆盖前备份丢失：" + it.BeforeVaultPath;
                }
            }
            else if (it.Action == "delete")
            {
                if (File.Exists(it.SrcPath) || Directory.Exists(it.SrcPath))
                    return "原位置已被新文件占用：" + it.SrcPath;
                if (string.IsNullOrEmpty(it.BeforeVaultPath) || (!File.Exists(it.BeforeVaultPath) && !Directory.Exists(it.BeforeVaultPath)))
                    return "Vault 删除备份丢失：" + it.BeforeVaultPath;
            }
            else if (it.Action == "mkdir")
            {
                if (Directory.Exists(it.DstPath))
                {
                    string dirKey = FileFingerprint.PathKey(it.DstPath);
                    foreach (string entry in Directory.GetFileSystemEntries(it.DstPath))
                    {
                        string eKey = FileFingerprint.PathKey(entry);
                        bool belongsToBatch = false;
                        if (batchItems != null)
                        {
                            foreach (var bi in batchItems)
                            {
                                string dKey = FileFingerprint.PathKey(bi.DstPath ?? "");
                                if (!string.IsNullOrEmpty(dKey) && (dKey == eKey || dKey.StartsWith(eKey + "\\", StringComparison.Ordinal)))
                                {
                                    belongsToBatch = true;
                                    break;
                                }
                            }
                        }
                        if (!belongsToBatch && !string.Equals(dirKey, eKey, StringComparison.Ordinal))
                            return "新建目录内存在外部新增文件，无法直接删除：" + it.DstPath;
                    }
                }
            }
            return null;
        }

        string CheckRedoItemConflict(UndoOpItem it)
        {
            if (it.Action == "copy")
            {
                if (string.IsNullOrEmpty(it.AfterVaultPath) || (!File.Exists(it.AfterVaultPath) && !Directory.Exists(it.AfterVaultPath)))
                    return "Vault 停放副本丢失：" + it.AfterVaultPath;
                if (!it.DstBeforeExists && (File.Exists(it.DstPath) || Directory.Exists(it.DstPath)))
                    return "目标位置已被外部新文件占用：" + it.DstPath;
                if (it.DstBeforeExists)
                {
                    var curDst = FileFingerprint.Capture(it.DstPath);
                    if (!curDst.Exists) return "原被覆盖旧文件已不存在，无法再次入 Vault：" + it.DstPath;
                }
            }
            else if (it.Action == "move" || it.Action == "rename")
            {
                var curSrc = FileFingerprint.Capture(it.SrcPath);
                if (!curSrc.Exists) return "源文件已不存在：" + it.SrcPath;
                if (!it.DstBeforeExists && !string.Equals(it.SrcPathKey, it.DstPathKey, StringComparison.Ordinal)
                    && (File.Exists(it.DstPath) || Directory.Exists(it.DstPath)))
                    return "目标位置已被占用：" + it.DstPath;
            }
            else if (it.Action == "delete")
            {
                if (!File.Exists(it.SrcPath) && !Directory.Exists(it.SrcPath))
                    return "待删除目标已不存在：" + it.SrcPath;
            }
            return null;
        }

        void ExecuteUndoItemFs(SqliteDb db, UndoOpNode node, UndoOpItem it, bool force, long ts, long expiresAt)
        {
            if (it.Action == "copy")
            {
                // 把本次复制产物移入 Vault 作为 after_image（供重做）
                if (File.Exists(it.DstPath) || Directory.Exists(it.DstPath))
                {
                    string afterPath = !string.IsNullOrEmpty(it.AfterVaultPath)
                        ? it.AfterVaultPath
                        : VaultManager.BuildVaultPath(node.OpUuid, it.Seq, "after_image", it.DstPath);
                    VaultManager.MoveToVault(it.DstPath, afterPath);
                    UpsertVaultEntry(db, node.Id, it.Id, "after_image", afterPath, it.DstPath,
                        FileFingerprint.GetVolumeKey(afterPath), it.DstAfterSize ?? 0, "active", ts, expiresAt);
                }
                if (it.DstBeforeExists && !string.IsNullOrEmpty(it.BeforeVaultPath))
                {
                    VaultManager.RestoreFromVault(it.BeforeVaultPath, it.DstPath, force);
                    UpdateVaultState(db, it.Id, "before_image", "restored", ts);
                }
            }
            else if (it.Action == "move" || it.Action == "rename")
            {
                string parent = Path.GetDirectoryName(it.SrcPath);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                VaultManager.RestoreFromVault(it.DstPath, it.SrcPath, force);
                if (it.DstBeforeExists && !string.IsNullOrEmpty(it.BeforeVaultPath))
                {
                    VaultManager.RestoreFromVault(it.BeforeVaultPath, it.DstPath, force);
                    UpdateVaultState(db, it.Id, "before_image", "restored", ts);
                }
            }
            else if (it.Action == "delete")
            {
                VaultManager.RestoreFromVault(it.BeforeVaultPath, it.SrcPath, force);
                UpdateVaultState(db, it.Id, "before_image", "restored", ts);
            }
            else if (it.Action == "mkdir")
            {
                if (Directory.Exists(it.DstPath) && VaultManager.IsDirectoryEmpty(it.DstPath))
                    Directory.Delete(it.DstPath, false);
            }
            else if (it.Action == "rmdir")
            {
                if (!Directory.Exists(it.SrcPath))
                    Directory.CreateDirectory(it.SrcPath);
            }
        }

        void ExecuteRedoItemFs(SqliteDb db, UndoOpItem it, bool force, long ts)
        {
            if (it.Action == "copy")
            {
                if (it.DstBeforeExists && (File.Exists(it.DstPath) || Directory.Exists(it.DstPath)) && !string.IsNullOrEmpty(it.BeforeVaultPath))
                {
                    VaultManager.MoveToVault(it.DstPath, it.BeforeVaultPath);
                    UpdateVaultState(db, it.Id, "before_image", "active", ts);
                }
                VaultManager.RestoreFromVault(it.AfterVaultPath, it.DstPath, force);
                UpdateVaultState(db, it.Id, "after_image", "restored", ts);
            }
            else if (it.Action == "move" || it.Action == "rename")
            {
                if (it.DstBeforeExists && (File.Exists(it.DstPath) || Directory.Exists(it.DstPath)) && !string.IsNullOrEmpty(it.BeforeVaultPath))
                {
                    VaultManager.MoveToVault(it.DstPath, it.BeforeVaultPath);
                    UpdateVaultState(db, it.Id, "before_image", "active", ts);
                }
                string parent = Path.GetDirectoryName(it.DstPath);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                VaultManager.RestoreFromVault(it.SrcPath, it.DstPath, force);
            }
            else if (it.Action == "delete")
            {
                VaultManager.MoveToVault(it.SrcPath, it.BeforeVaultPath);
                UpdateVaultState(db, it.Id, "before_image", "active", ts);
            }
            else if (it.Action == "mkdir")
            {
                if (!Directory.Exists(it.DstPath))
                    Directory.CreateDirectory(it.DstPath);
            }
            else if (it.Action == "rmdir")
            {
                if (Directory.Exists(it.SrcPath) && VaultManager.IsDirectoryEmpty(it.SrcPath))
                    Directory.Delete(it.SrcPath, false);
            }
        }

        // ---------------------------------------------------------------- 崩溃恢复（Daemon 启动对账）

        public void RunCrashRecoveryOnStartup()
        {
            if (!Available) return;
            IngestInboxManifests();

            lock (_dbLock)
            {
                using (var db = OpenRw())
                {
                    var pendingOps = new List<UndoOpNode>();
                    using (var st = db.Prepare("SELECT id, op_uuid, parent_id, last_child_id, kind, title, target_summary, source, state, undoable, engine, engine_pid, engine_started_at, item_count, total_bytes, created_at, started_at, finished_at, updated_at, error_code, error_message FROM operations WHERE state IN ('planned','running','undoing','redoing') ORDER BY id ASC;"))
                    {
                        while (st.Step()) pendingOps.Add(ReadNodeRow(st));
                    }

                    foreach (var op in pendingOps)
                    {
                        long now = FileFingerprint.NowUnixMs();
                        if (op.State == "running" && IsEngineProcessStillAlive(op.EnginePid, op.EngineStartedAt))
                        {
                            Log("崩溃恢复：节点 #" + op.Id + " 引擎仍在运行，跳过等待清单。");
                            continue;
                        }

                        string outManifest = Path.Combine(UndoTreeSchema.InboxDir, "out_" + op.OpUuid + ".jsonl");
                        if (op.State == "running" && File.Exists(outManifest))
                        {
                            IngestManifest(op.OpUuid, outManifest);
                            continue;
                        }

                        var items = QueryItemsForOp(db, op.Id);
                        db.RunInTransaction(() =>
                        {
                            if (op.State == "planned")
                            {
                                // 检查是否有预备份需要退回
                                foreach (var it in items)
                                    RestoreFailedItemBackupIfAny(db, it, now);
                                db.Exec(string.Format("UPDATE operations SET state='cancelled', undoable=0, updated_at={0}, error_message='崩溃恢复：未启动已取消' WHERE id={1};", now, op.Id));
                                InsertEvent(db, op.Id, null, now, "crash_recovery", "planned -> cancelled");
                            }
                            else if (op.State == "running")
                            {
                                int doneCount = 0, failCount = 0, conflictCount = 0;
                                foreach (var it in items)
                                {
                                    var curDst = !string.IsNullOrEmpty(it.DstPath) ? FileFingerprint.Capture(it.DstPath) : new FileFingerprintInfo();
                                    if (it.Action == "mkdir" && curDst.Exists && curDst.IsDir)
                                    {
                                        doneCount++;
                                        UpdateItemAfterForward(db, it.Id, "done", curDst, "none", null, null, now);
                                    }
                                    else if (curDst.Exists && !it.IsDir && it.SrcSize.HasValue && curDst.Size == it.SrcSize.Value)
                                    {
                                        doneCount++;
                                        UpdateItemAfterForward(db, it.Id, "done", curDst, "none", null, null, now);
                                    }
                                    else if (!curDst.Exists && (string.IsNullOrEmpty(it.SrcPath) || File.Exists(it.SrcPath) || Directory.Exists(it.SrcPath)))
                                    {
                                        failCount++;
                                        UpdateItemAfterForward(db, it.Id, "failed", null, "none", "crash_incomplete", "崩溃前未完成", now);
                                        RestoreFailedItemBackupIfAny(db, it, now);
                                    }
                                    else
                                    {
                                        conflictCount++;
                                        UpdateItemStateOnly(db, it.Id, "conflict", "crash_unknown", "崩溃恢复状态不明", now);
                                    }
                                }
                                string finalState = conflictCount > 0 ? "conflict" : (doneCount == items.Count ? "applied" : (doneCount > 0 ? "partially_applied" : "failed"));
                                db.Exec(string.Format("UPDATE operations SET state='{0}', undoable={1}, finished_at={2}, updated_at={2}, error_message='崩溃恢复对账' WHERE id={3};",
                                    finalState, (finalState == "applied" || finalState == "partially_applied") ? 1 : 0, now, op.Id));
                                if (finalState == "applied" || finalState == "partially_applied")
                                    SetMeta(db, "current_op_id", op.Id.ToString(), now);
                                InsertEvent(db, op.Id, null, now, "crash_recovery", "running -> " + finalState);
                            }
                            else
                            {
                                // undoing / redoing 中途崩溃：标 conflict 交由用户确认
                                db.Exec(string.Format("UPDATE operations SET state='conflict', updated_at={0}, error_message='崩溃恢复：撤销/重做中途中断' WHERE id={1};", now, op.Id));
                                InsertEvent(db, op.Id, null, now, "crash_recovery", op.State + " -> conflict");
                            }
                        });
                    }
                }
            }
        }

        static bool IsEngineProcessStillAlive(int? pid, long? startedAtMs)
        {
            if (!pid.HasValue || pid.Value <= 0) return false;
            try
            {
                using (var p = Process.GetProcessById(pid.Value))
                {
                    if (p.HasExited) return false;
                    if (!string.Equals(p.ProcessName, "FastCopyEngine", StringComparison.OrdinalIgnoreCase)) return false;
                    if (startedAtMs.HasValue)
                    {
                        long actualStart = FileFingerprint.ToUnixMs(p.StartTime);
                        if (Math.Abs(actualStart - startedAtMs.Value) > 10000) return false;
                    }
                    return true;
                }
            }
            catch { return false; }
        }

        // ---------------------------------------------------------------- Vault 清理与后台哈希

        public VaultCleanupPreview PreviewVaultCleanup(bool forceAllExpiredOrOverCap)
        {
            var prev = new VaultCleanupPreview();
            if (!Available || !File.Exists(UndoTreeSchema.DbPath)) return prev;
            lock (_dbLock)
            {
                using (var db = OpenRw())
                {
                    var targets = SelectVaultCleanupTargets(db, forceAllExpiredOrOverCap);
                    var ops = new HashSet<long>();
                    foreach (var t in targets)
                    {
                        prev.CandidateEntries++;
                        prev.ReclaimBytes += t.SizeBytes;
                        ops.Add(t.OpId);
                    }
                    prev.WillExpireOps = ops.Count;
                }
            }
            return prev;
        }

        public UndoExecResult ExecuteVaultCleanup(bool includeOverCapacity)
        {
            if (!Available) return new UndoExecResult { Message = "撤销树未就绪" };
            lock (_dbLock)
            {
                using (var db = OpenRw())
                {
                    var targets = SelectVaultCleanupTargets(db, includeOverCapacity);
                    if (targets.Count == 0)
                        return new UndoExecResult { Success = true, Message = "Vault 空间与保留期均在阈值内，无需清理。" };

                    long freed = 0;
                    var affectedOps = new HashSet<long>();
                    db.RunInTransaction(() =>
                    {
                        long now = FileFingerprint.NowUnixMs();
                        foreach (var t in targets)
                        {
                            VaultManager.DeleteVaultFile(t.VaultPath);
                            freed += t.SizeBytes;
                            affectedOps.Add(t.OpId);
                            db.Exec(string.Format("UPDATE vault_entries SET state='deleted', updated_at={0} WHERE id={1};", now, t.EntryId));
                            db.Exec(string.Format("UPDATE items SET state='expired', updated_at={0} WHERE id={1} AND state IN ('done','undone','conflict');", now, t.ItemId));
                        }
                        foreach (long opId in affectedOps)
                        {
                            db.Exec(string.Format("UPDATE operations SET state='expired', undoable=0, updated_at={0}, error_message='Vault 备份已清理过期' WHERE id={1} AND state NOT IN ('barrier','legacy');", now, opId));
                            InsertEvent(db, opId, null, now, "vault_expired", "清理 Vault 备份并置过期");
                        }
                    });

                    return new UndoExecResult
                    {
                        Success = true,
                        AffectedItems = targets.Count,
                        Message = string.Format("✔ 已清理 {0} 个 Vault 备份（释放 {1}），{2} 条历史节点标记为已过期。",
                            targets.Count, FormatUtil.FormatBytes(freed), affectedOps.Count)
                    };
                }
            }
        }

        class VaultCleanupCandidate
        {
            public long EntryId;
            public long OpId;
            public long ItemId;
            public string VaultPath;
            public long SizeBytes;
            public long CreatedAt;
            public long? ExpiresAt;
            public bool OnActiveChain;
        }

        List<VaultCleanupCandidate> SelectVaultCleanupTargets(SqliteDb db, bool includeOverCapacity)
        {
            long now = FileFingerprint.NowUnixMs();
            long cap = ReadMetaInt64(db, "vault_capacity_bytes") ?? 21474836480L;
            long? curOp = ReadMetaInt64(db, "current_op_id");
            var activeChain = new HashSet<long>();
            if (curOp.HasValue)
            {
                foreach (var n in GetAncestorChainRootToNode(db, curOp.Value))
                    activeChain.Add(n.Id);
            }

            var allActive = new List<VaultCleanupCandidate>();
            long totalActiveBytes = 0;
            using (var st = db.Prepare("SELECT id, op_id, item_id, vault_path, COALESCE(size_bytes,0), created_at, expires_at FROM vault_entries WHERE state='active' ORDER BY created_at ASC;"))
            {
                while (st.Step())
                {
                    var c = new VaultCleanupCandidate
                    {
                        EntryId = st.GetInt64(0),
                        OpId = st.GetInt64(1),
                        ItemId = st.GetInt64(2),
                        VaultPath = st.GetText(3),
                        SizeBytes = st.GetInt64(4),
                        CreatedAt = st.GetInt64(5),
                        ExpiresAt = st.GetNullableInt64(6)
                    };
                    c.OnActiveChain = activeChain.Contains(c.OpId);
                    allActive.Add(c);
                    totalActiveBytes += c.SizeBytes;
                }
            }

            // 排序：非当前链分支优先，再按创建时间从旧到新
            allActive.Sort((a, b) =>
            {
                int cmp = a.OnActiveChain.CompareTo(b.OnActiveChain);
                return cmp != 0 ? cmp : a.CreatedAt.CompareTo(b.CreatedAt);
            });

            var result = new List<VaultCleanupCandidate>();
            var picked = new HashSet<long>();
            foreach (var c in allActive)
            {
                if (c.ExpiresAt.HasValue && c.ExpiresAt.Value < now)
                {
                    result.Add(c);
                    picked.Add(c.EntryId);
                    totalActiveBytes -= c.SizeBytes;
                }
            }
            if (includeOverCapacity && cap > 0 && totalActiveBytes > cap)
            {
                foreach (var c in allActive)
                {
                    if (totalActiveBytes <= cap) break;
                    if (picked.Contains(c.EntryId)) continue;
                    result.Add(c);
                    picked.Add(c.EntryId);
                    totalActiveBytes -= c.SizeBytes;
                }
            }
            return result;
        }

        public bool ProcessOnePendingHash()
        {
            if (!Available || !File.Exists(UndoTreeSchema.DbPath)) return false;
            long itemId = 0;
            string dstPath = null;
            lock (_dbLock)
            {
                using (var db = OpenRw())
                using (var st = db.Prepare("SELECT id, dst_path FROM items WHERE hash_state='pending' AND state='done' AND is_dir=0 LIMIT 1;"))
                {
                    if (!st.Step()) return false;
                    itemId = st.GetInt64(0);
                    dstPath = st.GetText(1);
                }
            }

            string hex = null;
            bool ok = false;
            if (!string.IsNullOrEmpty(dstPath) && File.Exists(dstPath))
            {
                try { hex = FileFingerprint.ComputeSha256(dstPath); ok = !string.IsNullOrEmpty(hex); } catch { }
            }

            lock (_dbLock)
            {
                using (var db = OpenRw())
                using (var up = db.Prepare("UPDATE items SET hash_dst_after=?, hash_state=?, updated_at=? WHERE id=?;"))
                {
                    up.BindText(1, hex);
                    up.BindText(2, ok ? "done" : "failed");
                    up.BindInt64(3, FileFingerprint.NowUnixMs());
                    up.BindInt64(4, itemId);
                    up.ExecuteNonQuery();
                }
            }
            return true;
        }

        // ---------------------------------------------------------------- SQL 基础辅助

        static long? ReadMetaInt64(SqliteDb db, string key)
        {
            using (var st = db.Prepare("SELECT value FROM meta WHERE key=?;"))
            {
                st.BindText(1, key);
                if (!st.Step()) return null;
                string v = st.GetText(0);
                long num;
                if (!string.IsNullOrEmpty(v) && long.TryParse(v, out num)) return num;
                return null;
            }
        }

        static void SetMeta(SqliteDb db, string key, string value, long now)
        {
            using (var st = db.Prepare("INSERT INTO meta(key,value,updated_at) VALUES(?,?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value, updated_at=excluded.updated_at;"))
            {
                st.BindText(1, key);
                st.BindText(2, value);
                st.BindInt64(3, now);
                st.ExecuteNonQuery();
            }
        }

        static void SetParentLastChild(SqliteDb db, long parentId, long childId, long now)
        {
            using (var st = db.Prepare("UPDATE operations SET last_child_id=?, updated_at=? WHERE id=?;"))
            {
                st.BindInt64(1, childId);
                st.BindInt64(2, now);
                st.BindInt64(3, parentId);
                st.ExecuteNonQuery();
            }
        }

        static long InsertOperation(
            SqliteDb db, string opUuid, long? parentId, string kind, string title,
            string targetSummary, string source, string state, bool undoable, string engine,
            int itemCount, long totalBytes, long now)
        {
            using (var st = db.Prepare(@"INSERT INTO operations
                (op_uuid,parent_id,kind,title,target_summary,source,state,undoable,engine,item_count,total_bytes,created_at,updated_at)
                VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?);"))
            {
                st.BindText(1, opUuid);
                st.BindNullableInt64(2, parentId);
                st.BindText(3, kind);
                st.BindText(4, title);
                st.BindText(5, targetSummary);
                st.BindText(6, source);
                st.BindText(7, state);
                st.BindInt(8, undoable ? 1 : 0);
                st.BindText(9, engine);
                st.BindInt(10, itemCount);
                st.BindInt64(11, totalBytes);
                st.BindInt64(12, now);
                st.BindInt64(13, now);
                st.ExecuteNonQuery();
            }
            return db.LastInsertRowId();
        }

        static long InsertItem(
            SqliteDb db, long opId, int seq, string action, bool isDir, string src, string dst,
            FileFingerprintInfo srcFp, FileFingerprintInfo dstBeforeFp, long now)
        {
            using (var st = db.Prepare(@"INSERT INTO items
                (op_id,seq,action,is_dir,src_path,src_path_key,dst_path,dst_path_key,state,
                 src_volume,src_file_id,src_size,src_mtime_utc,
                 dst_before_exists,dst_before_volume,dst_before_file_id,dst_before_size,dst_before_mtime_utc,
                 created_at,updated_at)
                VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?);"))
            {
                st.BindInt64(1, opId);
                st.BindInt(2, seq);
                st.BindText(3, action);
                st.BindInt(4, isDir ? 1 : 0);
                st.BindText(5, src);
                st.BindText(6, FileFingerprint.PathKey(src));
                st.BindText(7, dst);
                st.BindText(8, FileFingerprint.PathKey(dst));
                st.BindText(9, "planned");
                st.BindText(10, srcFp != null ? srcFp.VolumeSerial : null);
                st.BindText(11, srcFp != null ? srcFp.FileId128 : null);
                st.BindNullableInt64(12, srcFp != null ? (long?)srcFp.Size : null);
                st.BindNullableInt64(13, srcFp != null ? (long?)srcFp.MtimeUtcMs : null);
                bool bef = dstBeforeFp != null && dstBeforeFp.Exists;
                st.BindInt(14, bef ? 1 : 0);
                st.BindText(15, bef ? dstBeforeFp.VolumeSerial : null);
                st.BindText(16, bef ? dstBeforeFp.FileId128 : null);
                st.BindNullableInt64(17, bef ? (long?)dstBeforeFp.Size : null);
                st.BindNullableInt64(18, bef ? (long?)dstBeforeFp.MtimeUtcMs : null);
                st.BindInt64(19, now);
                st.BindInt64(20, now);
                st.ExecuteNonQuery();
            }
            return db.LastInsertRowId();
        }

        static void InsertVaultEntry(
            SqliteDb db, long opId, long itemId, string role, string vaultPath, string origPath,
            string volKey, long sizeBytes, string state, long now, long expiresAt)
        {
            using (var st = db.Prepare(@"INSERT INTO vault_entries
                (op_id,item_id,role,vault_path,original_path,volume_key,size_bytes,state,created_at,expires_at,updated_at)
                VALUES(?,?,?,?,?,?,?,?,?,?,?);"))
            {
                st.BindInt64(1, opId);
                st.BindInt64(2, itemId);
                st.BindText(3, role);
                st.BindText(4, vaultPath);
                st.BindText(5, origPath);
                st.BindText(6, volKey);
                st.BindInt64(7, sizeBytes);
                st.BindText(8, state);
                st.BindInt64(9, now);
                st.BindInt64(10, expiresAt);
                st.BindInt64(11, now);
                st.ExecuteNonQuery();
            }
        }

        static void UpsertVaultEntry(
            SqliteDb db, long opId, long itemId, string role, string vaultPath, string origPath,
            string volKey, long sizeBytes, string state, long now, long expiresAt)
        {
            using (var st = db.Prepare(@"INSERT INTO vault_entries
                (op_id,item_id,role,vault_path,original_path,volume_key,size_bytes,state,created_at,expires_at,updated_at)
                VALUES(?,?,?,?,?,?,?,?,?,?,?)
                ON CONFLICT(item_id,role) DO UPDATE SET vault_path=excluded.vault_path, state=excluded.state, updated_at=excluded.updated_at;"))
            {
                st.BindInt64(1, opId);
                st.BindInt64(2, itemId);
                st.BindText(3, role);
                st.BindText(4, vaultPath);
                st.BindText(5, origPath);
                st.BindText(6, volKey);
                st.BindInt64(7, sizeBytes);
                st.BindText(8, state);
                st.BindInt64(9, now);
                st.BindInt64(10, expiresAt);
                st.BindInt64(11, now);
                st.ExecuteNonQuery();
            }
        }

        static void UpdateVaultState(SqliteDb db, long itemId, string role, string state, long now)
        {
            using (var st = db.Prepare("UPDATE vault_entries SET state=?, updated_at=? WHERE item_id=? AND role=?;"))
            {
                st.BindText(1, state);
                st.BindInt64(2, now);
                st.BindInt64(3, itemId);
                st.BindText(4, role);
                st.ExecuteNonQuery();
            }
        }

        static void UpdateItemAfterForward(
            SqliteDb db, long itemId, string state, FileFingerprintInfo afterFp,
            string hashState, string errCode, string errMsg, long now)
        {
            using (var st = db.Prepare(@"UPDATE items SET state=?, dst_after_volume=?, dst_after_file_id=?, dst_after_size=?, dst_after_mtime_utc=?,
                hash_state=?, last_error_code=?, last_error_message=?, updated_at=? WHERE id=?;"))
            {
                st.BindText(1, state);
                bool hasAfter = afterFp != null && afterFp.Exists;
                st.BindText(2, hasAfter ? afterFp.VolumeSerial : null);
                st.BindText(3, hasAfter ? afterFp.FileId128 : null);
                st.BindNullableInt64(4, hasAfter ? (long?)afterFp.Size : null);
                st.BindNullableInt64(5, hasAfter ? (long?)afterFp.MtimeUtcMs : null);
                st.BindText(6, hashState ?? "none");
                st.BindText(7, errCode);
                st.BindText(8, errMsg);
                st.BindInt64(9, now);
                st.BindInt64(10, itemId);
                st.ExecuteNonQuery();
            }
        }

        static void UpdateItemStateOnly(SqliteDb db, long itemId, string state, string errCode, string errMsg, long now)
        {
            using (var st = db.Prepare("UPDATE items SET state=?, last_error_code=?, last_error_message=?, updated_at=? WHERE id=?;"))
            {
                st.BindText(1, state);
                st.BindText(2, errCode);
                st.BindText(3, errMsg);
                st.BindInt64(4, now);
                st.BindInt64(5, itemId);
                st.ExecuteNonQuery();
            }
        }

        static void MarkConflict(SqliteDb db, long opId, long itemId, string eventName, string reason)
        {
            long now = FileFingerprint.NowUnixMs();
            db.RunInTransaction(() =>
            {
                UpdateItemStateOnly(db, itemId, "conflict", eventName, reason, now);
                using (var up = db.Prepare("UPDATE operations SET state='conflict', updated_at=?, error_code=?, error_message=? WHERE id=?;"))
                {
                    up.BindInt64(1, now);
                    up.BindText(2, eventName);
                    up.BindText(3, reason);
                    up.BindInt64(4, opId);
                    up.ExecuteNonQuery();
                }
                InsertEvent(db, opId, itemId, now, eventName, reason);
            });
        }

        static void InsertEvent(SqliteDb db, long opId, long? itemId, long ts, string ev, string detail)
        {
            using (var st = db.Prepare("INSERT INTO op_events(op_id,item_id,ts,event,detail) VALUES(?,?,?,?,?);"))
            {
                st.BindInt64(1, opId);
                st.BindNullableInt64(2, itemId);
                st.BindInt64(3, ts);
                st.BindText(4, ev);
                st.BindText(5, detail);
                st.ExecuteNonQuery();
            }
        }

        static List<UndoOpNode> QueryAllNodes(SqliteDb db)
        {
            var list = new List<UndoOpNode>();
            using (var st = db.Prepare("SELECT id, op_uuid, parent_id, last_child_id, kind, title, target_summary, source, state, undoable, engine, engine_pid, engine_started_at, item_count, total_bytes, created_at, started_at, finished_at, updated_at, error_code, error_message FROM operations ORDER BY id ASC;"))
            {
                while (st.Step()) list.Add(ReadNodeRow(st));
            }
            return list;
        }

        static UndoOpNode QueryNodeById(SqliteDb db, long id)
        {
            using (var st = db.Prepare("SELECT id, op_uuid, parent_id, last_child_id, kind, title, target_summary, source, state, undoable, engine, engine_pid, engine_started_at, item_count, total_bytes, created_at, started_at, finished_at, updated_at, error_code, error_message FROM operations WHERE id=?;"))
            {
                st.BindInt64(1, id);
                return st.Step() ? ReadNodeRow(st) : null;
            }
        }

        static UndoOpNode QueryNodeByUuid(SqliteDb db, string uuid)
        {
            using (var st = db.Prepare("SELECT id, op_uuid, parent_id, last_child_id, kind, title, target_summary, source, state, undoable, engine, engine_pid, engine_started_at, item_count, total_bytes, created_at, started_at, finished_at, updated_at, error_code, error_message FROM operations WHERE op_uuid=?;"))
            {
                st.BindText(1, uuid);
                return st.Step() ? ReadNodeRow(st) : null;
            }
        }

        static List<UndoOpNode> GetAncestorChainRootToNode(SqliteDb db, long nodeId)
        {
            var list = new List<UndoOpNode>();
            using (var st = db.Prepare(@"
                WITH RECURSIVE anc(id, parent_id, depth) AS (
                    SELECT id, parent_id, 0 FROM operations WHERE id = ?
                    UNION ALL
                    SELECT o.id, o.parent_id, a.depth + 1 FROM operations o JOIN anc a ON o.id = a.parent_id
                )
                SELECT o.id, o.op_uuid, o.parent_id, o.last_child_id, o.kind, o.title, o.target_summary, o.source, o.state, o.undoable, o.engine, o.engine_pid, o.engine_started_at, o.item_count, o.total_bytes, o.created_at, o.started_at, o.finished_at, o.updated_at, o.error_code, o.error_message
                FROM anc a JOIN operations o ON o.id = a.id
                ORDER BY a.depth DESC;"))
            {
                st.BindInt64(1, nodeId);
                while (st.Step()) list.Add(ReadNodeRow(st));
            }
            return list;
        }

        static UndoOpNode ReadNodeRow(SqliteStmt st)
        {
            return new UndoOpNode
            {
                Id = st.GetInt64(0),
                OpUuid = st.GetText(1),
                ParentId = st.GetNullableInt64(2),
                LastChildId = st.GetNullableInt64(3),
                Kind = st.GetText(4),
                Title = st.GetText(5),
                TargetSummary = st.GetText(6),
                Source = st.GetText(7),
                State = st.GetText(8),
                Undoable = st.GetInt(9) != 0,
                Engine = st.GetText(10),
                EnginePid = st.IsNull(11) ? (int?)null : st.GetInt(11),
                EngineStartedAt = st.GetNullableInt64(12),
                ItemCount = st.GetInt(13),
                TotalBytes = st.GetInt64(14),
                CreatedAt = st.GetInt64(15),
                StartedAt = st.GetNullableInt64(16),
                FinishedAt = st.GetNullableInt64(17),
                UpdatedAt = st.GetInt64(18),
                ErrorCode = st.GetText(19),
                ErrorMessage = st.GetText(20)
            };
        }

        static List<UndoOpItem> QueryItemsForOp(SqliteDb db, long opId)
        {
            var list = new List<UndoOpItem>();
            using (var st = db.Prepare(@"
                SELECT i.id, i.op_id, i.seq, i.action, i.is_dir, i.src_path, i.src_path_key, i.dst_path, i.dst_path_key, i.state,
                       i.src_volume, i.src_file_id, i.src_size, i.src_mtime_utc,
                       i.dst_before_exists, i.dst_before_volume, i.dst_before_file_id, i.dst_before_size, i.dst_before_mtime_utc,
                       i.dst_after_volume, i.dst_after_file_id, i.dst_after_size, i.dst_after_mtime_utc,
                       i.hash_src, i.hash_dst_before, i.hash_dst_after, i.hash_state, i.attempts, i.last_error_code, i.last_error_message,
                       vb.vault_path, vb.state, va.vault_path, va.state
                FROM items i
                LEFT JOIN vault_entries vb ON vb.item_id = i.id AND vb.role = 'before_image'
                LEFT JOIN vault_entries va ON va.item_id = i.id AND va.role = 'after_image'
                WHERE i.op_id = ?
                ORDER BY i.seq ASC;"))
            {
                st.BindInt64(1, opId);
                while (st.Step())
                {
                    list.Add(new UndoOpItem
                    {
                        Id = st.GetInt64(0),
                        OpId = st.GetInt64(1),
                        Seq = st.GetInt(2),
                        Action = st.GetText(3),
                        IsDir = st.GetInt(4) != 0,
                        SrcPath = st.GetText(5),
                        SrcPathKey = st.GetText(6),
                        DstPath = st.GetText(7),
                        DstPathKey = st.GetText(8),
                        State = st.GetText(9),
                        SrcVolume = st.GetText(10),
                        SrcFileId = st.GetText(11),
                        SrcSize = st.GetNullableInt64(12),
                        SrcMtimeUtc = st.GetNullableInt64(13),
                        DstBeforeExists = st.GetInt(14) != 0,
                        DstBeforeVolume = st.GetText(15),
                        DstBeforeFileId = st.GetText(16),
                        DstBeforeSize = st.GetNullableInt64(17),
                        DstBeforeMtimeUtc = st.GetNullableInt64(18),
                        DstAfterVolume = st.GetText(19),
                        DstAfterFileId = st.GetText(20),
                        DstAfterSize = st.GetNullableInt64(21),
                        DstAfterMtimeUtc = st.GetNullableInt64(22),
                        HashSrc = st.GetText(23),
                        HashDstBefore = st.GetText(24),
                        HashDstAfter = st.GetText(25),
                        HashState = st.GetText(26),
                        Attempts = st.GetInt(27),
                        LastErrorCode = st.GetText(28),
                        LastErrorMessage = st.GetText(29),
                        BeforeVaultPath = st.GetText(30),
                        BeforeVaultState = st.GetText(31),
                        AfterVaultPath = st.GetText(32),
                        AfterVaultState = st.GetText(33)
                    });
                }
            }
            return list;
        }

        // ---------------------------------------------------------------- 批量事务执行（解散 / 归档 / 筛最新）

        public UndoExecResult ExecutePlannedBatch(
            string kind,
            string title,
            string targetSummary,
            string sourceTag,
            List<BatchActionDto> actions)
        {
            if (!Available) return new UndoExecResult { Message = "撤销树未就绪：" + ProbeError };
            if (actions == null || actions.Count == 0) return new UndoExecResult { Message = "没有需要执行的操作项。" };

            string validKind = (kind == "copy" || kind == "move" || kind == "mixed") ? kind : "mixed";
            string opUuid = Guid.NewGuid().ToString("N");
            long now = FileFingerprint.NowUnixMs();

            lock (_dbLock)
            {
                using (var db = OpenRw())
                {
                    long retentionDays = ReadMetaInt64(db, "vault_retention_days") ?? 30;
                    long expiresAt = now + retentionDays * 86400000L;

                    long opId = 0;
                    long totalBytes = 0;
                    int plannedCount = 0;
                    var execRows = new List<BatchActionDto>();
                    var createdDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    // 预解析目标冲突并计算总字节数
                    foreach (var raw in actions)
                    {
                        if (raw == null || string.IsNullOrEmpty(raw.Action)) continue;
                        string act = raw.Action.ToLowerInvariant();
                        string src = string.IsNullOrEmpty(raw.Src) ? null : FileFingerprint.NormalizePath(raw.Src);
                        string dst = string.IsNullOrEmpty(raw.Dst) ? null : FileFingerprint.NormalizePath(raw.Dst);
                        string conf = (raw.Conflict ?? "rename").ToLowerInvariant();

                        if (act == "mkdir")
                        {
                            if (string.IsNullOrEmpty(dst)) continue;
                            if (!Directory.Exists(dst) && !createdDirs.Contains(dst))
                            {
                                createdDirs.Add(dst);
                                execRows.Add(new BatchActionDto { Action = "mkdir", Dst = dst });
                                plannedCount++;
                            }
                        }
                        else if (act == "move" || act == "copy")
                        {
                            if (string.IsNullOrEmpty(src) || string.IsNullOrEmpty(dst) || !File.Exists(src)) continue;
                            if (string.Equals(FileFingerprint.PathKey(src), FileFingerprint.PathKey(dst), StringComparison.Ordinal))
                                continue;

                            if (File.Exists(dst))
                            {
                                if (conf == "skip") continue;
                                if (conf == "rename") dst = MakeCopyName(Path.GetDirectoryName(dst), Path.GetFileName(dst));
                            }
                            try { totalBytes += new FileInfo(src).Length; } catch { }
                            execRows.Add(new BatchActionDto { Action = act, Src = src, Dst = dst, Conflict = conf });
                            plannedCount++;
                        }
                        else if (act == "rmdir")
                        {
                            if (!string.IsNullOrEmpty(src) && Directory.Exists(src))
                            {
                                execRows.Add(new BatchActionDto { Action = "rmdir", Src = src });
                                plannedCount++;
                            }
                        }
                    }

                    if (execRows.Count == 0)
                        return new UndoExecResult { Success = true, AffectedItems = 0, Message = "全部项目已跳过或无需改动。" };

                    int ok = 0, fail = 0;
                    string lastErr = null;
                    var itemIds = new List<long>();
                    var srcFps = new List<FileFingerprintInfo>();
                    var befFps = new List<FileFingerprintInfo>();
                    var vaultBackupPaths = new List<string>();

                    db.RunInTransaction(() =>
                    {
                        long? curOp = ReadMetaInt64(db, "current_op_id");
                        opId = InsertOperation(db, opUuid, curOp, validKind, title ?? "批量文件整理",
                            targetSummary ?? "", sourceTag ?? "context_menu", "running", true, "ContextToolboxBatch",
                            plannedCount, totalBytes, now);

                        int seq = 0;
                        foreach (var row in execRows)
                        {
                            seq++;
                            bool isDir = (row.Action == "mkdir" || row.Action == "rmdir");
                            FileFingerprintInfo sFp = (!isDir && !string.IsNullOrEmpty(row.Src)) ? FileFingerprint.Capture(row.Src) : new FileFingerprintInfo();
                            FileFingerprintInfo bFp = (row.Action == "move" || row.Action == "copy") ? FileFingerprint.Capture(row.Dst) : new FileFingerprintInfo();
                            long itemId = InsertItem(db, opId, seq, row.Action, isDir, row.Src, row.Dst, sFp, bFp, now);

                            string vPath = null;
                            if (bFp.Exists && !bFp.IsDir && row.Conflict == "overwrite")
                            {
                                vPath = VaultManager.BuildVaultPath(opUuid, seq, "before_image", row.Dst);
                                InsertVaultEntry(db, opId, itemId, "before_image", vPath, row.Dst,
                                    FileFingerprint.GetVolumeKey(vPath), bFp.Size, "reserved", now, expiresAt);
                            }
                            itemIds.Add(itemId);
                            srcFps.Add(sFp);
                            befFps.Add(bFp);
                            vaultBackupPaths.Add(vPath);
                        }
                        InsertEvent(db, opId, null, now, "batch_start", string.Format("开始执行 {0} 项批量操作", execRows.Count));
                    });

                    // 实际执行文件系统操作 + 回填后指纹
                    for (int i = 0; i < execRows.Count; i++)
                    {
                        var row = execRows[i];
                        long iid = itemIds[i];
                        long ts = FileFingerprint.NowUnixMs();
                        try
                        {
                            if (row.Action == "mkdir")
                            {
                                if (!Directory.Exists(row.Dst)) Directory.CreateDirectory(row.Dst);
                                UpdateItemAfterForward(db, iid, "done", FileFingerprint.Capture(row.Dst), "none", null, null, ts);
                                ok++;
                            }
                            else if (row.Action == "move" || row.Action == "copy")
                            {
                                string parent = Path.GetDirectoryName(row.Dst);
                                if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent)) Directory.CreateDirectory(parent);

                                if (!string.IsNullOrEmpty(vaultBackupPaths[i]) && File.Exists(row.Dst))
                                {
                                    VaultManager.MoveToVault(row.Dst, vaultBackupPaths[i]);
                                    db.RunInTransaction(() => UpdateVaultState(db, iid, "before_image", "active", ts));
                                }

                                if (row.Action == "move")
                                    VaultManager.RestoreFromVault(row.Src, row.Dst, true);
                                else
                                {
                                    File.Copy(row.Src, row.Dst, true);
                                    try
                                    {
                                        var si = new FileInfo(row.Src);
                                        File.SetCreationTimeUtc(row.Dst, si.CreationTimeUtc);
                                        File.SetLastWriteTimeUtc(row.Dst, si.LastWriteTimeUtc);
                                    }
                                    catch { }
                                }

                                var afterFp = FileFingerprint.Capture(row.Dst);
                                string hState = (afterFp.Exists && !afterFp.IsDir && afterFp.Size <= 64L * 1024 * 1024) ? "pending" : "none";
                                UpdateItemAfterForward(db, iid, "done", afterFp, hState, null, null, ts);
                                ok++;
                            }
                            else if (row.Action == "rmdir")
                            {
                                if (Directory.Exists(row.Src) && VaultManager.IsDirectoryEmpty(row.Src))
                                    Directory.Delete(row.Src, false);
                                UpdateItemAfterForward(db, iid, "done", null, "none", null, null, ts);
                                ok++;
                            }
                        }
                        catch (Exception ex)
                        {
                            fail++;
                            lastErr = ex.Message;
                            UpdateItemAfterForward(db, iid, "failed", null, "none", "batch_err", ex.Message, ts);
                        }
                    }

                    long finTs = FileFingerprint.NowUnixMs();
                    string st = (ok == execRows.Count) ? "applied" : (ok > 0 ? "partially_applied" : "failed");
                    db.RunInTransaction(() =>
                    {
                        using (var up = db.Prepare("UPDATE operations SET state=?, undoable=?, finished_at=?, updated_at=?, error_message=? WHERE id=?;"))
                        {
                            up.BindText(1, st);
                            up.BindInt(2, ok > 0 ? 1 : 0);
                            up.BindInt64(3, finTs);
                            up.BindInt64(4, finTs);
                            up.BindText(5, lastErr);
                            up.BindInt64(6, opId);
                            up.ExecuteNonQuery();
                        }
                        if (ok > 0)
                        {
                            long? curOp = ReadMetaInt64(db, "current_op_id");
                            SetMeta(db, "current_op_id", opId.ToString(), finTs);
                            if (curOp.HasValue) SetParentLastChild(db, curOp.Value, opId, finTs);
                        }
                        InsertEvent(db, opId, null, finTs, "batch_finish", string.Format("done={0}, fail={1}", ok, fail));
                    });
                    InvalidateHookCaches();

                    return new UndoExecResult
                    {
                        Success = ok > 0,
                        AffectedItems = ok,
                        Message = fail == 0
                            ? string.Format("✔ 完成 {0} 项操作（已记入撤销树 #{1}）", ok, opId)
                            : string.Format("已完成 {0} 项，失败 {1} 项：{2}", ok, fail, lastErr)
                    };
                }
            }
        }

        // ---------------------------------------------------------------- 冲突转存（恢复到别的位置）& 外部变更屏障

        static string BuildUniqueRelocateTarget(string relocateDir, string origPath)
        {
            Directory.CreateDirectory(relocateDir);
            string baseName = Path.GetFileName((origPath ?? "").TrimEnd('\\'));
            if (string.IsNullOrEmpty(baseName)) baseName = "restored_item";
            string cand = Path.Combine(relocateDir, baseName);
            if (!File.Exists(cand) && !Directory.Exists(cand)) return cand;

            string stem = Path.GetFileNameWithoutExtension(baseName);
            string ext = Path.GetExtension(baseName);
            for (int i = 1; i < 9999; i++)
            {
                string next = Path.Combine(relocateDir, string.Format("{0}_恢复{1}{2}", stem, i, ext));
                if (!File.Exists(next) && !Directory.Exists(next)) return next;
            }
            return Path.Combine(relocateDir, stem + "_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ext);
        }

        string ExecuteUndoItemRelocate(SqliteDb db, UndoOpNode node, UndoOpItem it, string relocateDir, long ts, long expiresAt)
        {
            string savedPath = "";
            if (it.Action == "copy")
            {
                if (it.DstBeforeExists && !string.IsNullOrEmpty(it.BeforeVaultPath) && (File.Exists(it.BeforeVaultPath) || Directory.Exists(it.BeforeVaultPath)))
                {
                    savedPath = BuildUniqueRelocateTarget(relocateDir, it.DstPath);
                    SuppressPath(savedPath, 10000);
                    VaultManager.RestoreFromVault(it.BeforeVaultPath, savedPath, false);
                    UpdateVaultState(db, it.Id, "before_image", "restored", ts);
                }
                else if (File.Exists(it.DstPath) || Directory.Exists(it.DstPath))
                {
                    savedPath = BuildUniqueRelocateTarget(relocateDir, it.DstPath);
                    SuppressPath(savedPath, 10000);
                    VaultManager.RestoreFromVault(it.DstPath, savedPath, false);
                }
            }
            else if (it.Action == "move" || it.Action == "rename")
            {
                if (File.Exists(it.DstPath) || Directory.Exists(it.DstPath))
                {
                    savedPath = BuildUniqueRelocateTarget(relocateDir, it.SrcPath);
                    SuppressPath(savedPath, 10000);
                    VaultManager.RestoreFromVault(it.DstPath, savedPath, false);
                }
                if (it.DstBeforeExists && !string.IsNullOrEmpty(it.BeforeVaultPath) && (File.Exists(it.BeforeVaultPath) || Directory.Exists(it.BeforeVaultPath)))
                {
                    string extra = BuildUniqueRelocateTarget(relocateDir, it.DstPath);
                    SuppressPath(extra, 10000);
                    VaultManager.RestoreFromVault(it.BeforeVaultPath, extra, false);
                    UpdateVaultState(db, it.Id, "before_image", "restored", ts);
                    if (string.IsNullOrEmpty(savedPath)) savedPath = extra;
                }
            }
            else if (it.Action == "delete")
            {
                if (!string.IsNullOrEmpty(it.BeforeVaultPath) && (File.Exists(it.BeforeVaultPath) || Directory.Exists(it.BeforeVaultPath)))
                {
                    savedPath = BuildUniqueRelocateTarget(relocateDir, it.SrcPath);
                    SuppressPath(savedPath, 10000);
                    VaultManager.RestoreFromVault(it.BeforeVaultPath, savedPath, false);
                    UpdateVaultState(db, it.Id, "before_image", "restored", ts);
                }
            }
            return savedPath;
        }

        string ExecuteRedoItemRelocate(SqliteDb db, UndoOpItem it, string relocateDir, long ts)
        {
            string savedPath = "";
            if (it.Action == "copy" && !string.IsNullOrEmpty(it.AfterVaultPath) && (File.Exists(it.AfterVaultPath) || Directory.Exists(it.AfterVaultPath)))
            {
                savedPath = BuildUniqueRelocateTarget(relocateDir, it.DstPath);
                SuppressPath(savedPath, 10000);
                VaultManager.RestoreFromVault(it.AfterVaultPath, savedPath, false);
                UpdateVaultState(db, it.Id, "after_image", "restored", ts);
            }
            else if ((it.Action == "move" || it.Action == "rename") && (File.Exists(it.SrcPath) || Directory.Exists(it.SrcPath)))
            {
                savedPath = BuildUniqueRelocateTarget(relocateDir, it.DstPath);
                SuppressPath(savedPath, 10000);
                VaultManager.RestoreFromVault(it.SrcPath, savedPath, false);
            }
            return savedPath;
        }

        public static bool IsIgnoredExternalChangePath(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath)) return true;
            string low = fullPath.ToLowerInvariant();
            if (low.Contains(".contexttoolboxvault") || low.Contains("\\undo_tree.db") || low.Contains("\\toolbox_audit.db")) return true;
            string name = Path.GetFileName(low);
            if (string.IsNullOrEmpty(name)) return true;
            if (name.StartsWith("~$") || name == "desktop.ini" || name == "thumbs.db"
                || name.EndsWith(".tmp") || name.EndsWith(".part") || name.EndsWith(".crdownload") || name.EndsWith(".tbpart"))
                return true;
            return false;
        }

        public List<string> GetWatchedDirectories(int maxDirs = 24)
        {
            var dirs = new List<string>();
            if (!Available) return dirs;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            lock (_dbLock)
            {
                using (var db = OpenRw())
                {
                    long? curOp = ReadMetaInt64(db, "current_op_id");
                    if (!curOp.HasValue) return dirs;
                    var chain = GetAncestorChainRootToNode(db, curOp.Value);
                    for (int i = chain.Count - 1; i >= 0 && dirs.Count < maxDirs; i--)
                    {
                        var op = chain[i];
                        if (op.Kind == "barrier" || op.State == "barrier" || (op.State != "applied" && op.State != "partially_applied")) continue;
                        foreach (var it in QueryItemsForOp(db, op.Id))
                        {
                            foreach (string p in new[] { it.DstPath, it.SrcPath })
                            {
                                if (string.IsNullOrEmpty(p)) continue;
                                try
                                {
                                    string d = Path.GetDirectoryName(p.TrimEnd('\\'));
                                    if (!string.IsNullOrEmpty(d) && Directory.Exists(d) && seen.Add(d))
                                    {
                                        dirs.Add(d);
                                        if (dirs.Count >= maxDirs) return dirs;
                                    }
                                }
                                catch { }
                            }
                        }
                    }
                }
            }
            return dirs;
        }

        public bool InsertExternalBarrierIfImpacted(string fullPath, string changeKind, out string barrierMsg)
        {
            barrierMsg = null;
            if (!Available || IsIgnoredExternalChangePath(fullPath)) return false;
            if (IsPathSuppressed(fullPath)) return false;

            string pk = FileFingerprint.PathKey(fullPath);
            if (string.IsNullOrEmpty(pk)) return false;

            lock (_dbLock)
            {
                using (var db = OpenRw())
                {
                    long? curOp = ReadMetaInt64(db, "current_op_id");
                    if (!curOp.HasValue) return false;
                    var curNode = QueryNodeById(db, curOp.Value);
                    if (curNode == null || curNode.Kind == "barrier" || curNode.State == "barrier" || !curNode.Undoable)
                        return false;

                    var chain = GetAncestorChainRootToNode(db, curOp.Value);
                    var activeIds = new List<string>();
                    foreach (var n in chain)
                    {
                        if (n.State == "applied" || n.State == "partially_applied")
                            activeIds.Add(n.Id.ToString());
                    }
                    if (activeIds.Count == 0) return false;

                    bool impacted = false;
                    string sql = "SELECT dst_path_key, src_path_key FROM items WHERE state='done' AND op_id IN (" + string.Join(",", activeIds.ToArray()) + ");";
                    using (var st = db.Prepare(sql))
                    {
                        while (st.Step())
                        {
                            string dk = st.GetText(0) ?? "";
                            string sk = st.GetText(1) ?? "";
                            if ((!string.IsNullOrEmpty(dk) && (pk == dk || pk.StartsWith(dk + "\\", StringComparison.Ordinal)))
                                || (!string.IsNullOrEmpty(sk) && (pk == sk || pk.StartsWith(sk + "\\", StringComparison.Ordinal))))
                            {
                                impacted = true;
                                break;
                            }
                        }
                    }
                    if (!impacted) return false;

                    long now = FileFingerprint.NowUnixMs();
                    string title = "⚠ 外部变更屏障：" + Path.GetFileName(fullPath);
                    long barrierId = 0;
                    db.RunInTransaction(() =>
                    {
                        barrierId = InsertOperation(db, Guid.NewGuid().ToString("N"), curNode.Id, "barrier", title,
                            fullPath, "external", "barrier", false, "FsWatcher", 0, 0, now);
                        SetMeta(db, "current_op_id", barrierId.ToString(), now);
                        SetParentLastChild(db, curNode.Id, barrierId, now);
                        InsertEvent(db, barrierId, null, now, "external_barrier", (changeKind ?? "Modified") + ": " + fullPath);
                    });
                    InvalidateHookCaches();
                    barrierMsg = string.Format("检测到历史路径发生外部改动（{0}），已插入屏障节点 #{1}", Path.GetFileName(fullPath), barrierId);
                    return true;
                }
            }
        }
    }
}
