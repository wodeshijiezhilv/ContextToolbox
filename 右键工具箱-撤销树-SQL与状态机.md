# 右键工具箱 · 撤销树 SQL 与状态机

> 配套文件：`右键工具箱-撤销树-schema.sql`（建表脚本，已用 sqlite3 实测建库、
> 外键检查、完整性检查与递归祖先查询通过）。
> 前置设计见 `右键工具箱-撤销树设计清单.md`（含 2026-12-27 工程审阅修正版默认值）。

## 一、表结构总览

| 表 | 作用 |
|---|---|
| `meta` | 键值配置；`current_op_id` 是历史树当前指针（NULL = 站在根之前） |
| `operations` | 一次操作 = 一个树节点，`parent_id` 连成撤销树，`last_child_id` 记重做方向 |
| `items` | 操作涉及的每个文件/文件夹，含操作前后指纹与逐项状态 |
| `vault_entries` | Vault 备份本体登记：`before_image`（被覆盖/删除的旧文件）、`after_image`（撤销复制时停放的新文件） |
| `op_events` | 状态流转审计日志，排查与崩溃对账用 |
| `manifest_ingests` | FastCopyEngine 结果清单摄入记录，以 `op_uuid` 幂等 |

约定：

- 时间一律 INTEGER unix 毫秒（UTC），界面转本地时间展示
- 路径存规范化绝对路径（不带 `\\?\`），引擎执行时按需加前缀；
  `*_path_key` 为大写规范化路径，供外部变更匹配
- TransferDaemon 是唯一写入者；FastCopyEngine、LocalTransferForm 只交清单/发通知
- 每条连接设 `foreign_keys=ON`、`busy_timeout=5000`（这两项不持久化）；
  库级 `journal_mode=WAL`、`synchronous=FULL`（write-ahead 节点不能因断电丢失）

## 二、不变量（任何时刻都必须成立）

1. `current_op_id` 指向的节点，其祖先链上的节点状态为 `applied`（或 `partially_applied`），
   不在祖先链上的已执行节点状态为 `undone`（或 `partially_undone`）
2. 新操作节点的 `parent_id` = 创建时的 `current_op_id`；旧分支节点永不删除、永不改 parent
3. 动文件之前，节点与全部 items 已以 `planned` 状态落库（write-ahead）
4. 覆盖/删除类 item 在动手前，旧目标已移入 Vault 且 `vault_entries` 为 `active`；
   做不到时节点 `undoable=0` 且已事前提示用户
5. 指针移动与节点状态变更在同一个数据库事务里完成
6. `barrier`（外部变更屏障）与 `expired`（备份已清理）节点不可穿越：
   撤销/跳转到此为止，不假装能过去

## 三、状态机

### operations.state

```txt
planned ──► running ──► applied ──► undoing ──► undone ──► redoing ──► applied
              │            │           │           ▲           │
              │            │           ▼           │           ▼
              │            │      partially_undone ┘       conflict
              │            ▼
              │      partially_applied ──► undoing（只退成功的 items）
              ├──► failed        （全部 items 失败）
              └──► cancelled     （用户取消且已回滚/未动手）
applied / undone ──► expired     （Vault 备份被清理，undoable 同步置 0）
barrier / legacy                 （终态，不可穿越）
conflict ──► undoing / redoing   （用户选强制/跳过后重试）
         └─► applied / undone    （用户放弃，状态回退到冲突前）
```

### items.state

```txt
planned ──► running ──► done ──► undoing ──► undone ──► redoing ──► done
              │           │         │           ▲           │
              ├──► failed │         ▼           │           ▼
              └──► skipped│      conflict ──────┘       conflict
                          └──► expired（备份被清理）
```

### vault_entries.state

```txt
reserved ──► active ──► restored ──► active（重做时再次停放/备份）
               │  ▲
               │  └── missing（对账发现文件不在，节点标 conflict 待用户处理）
               ├──► expired ──► deleted（清理执行后）
               └────────────────► deleted
```

## 四、每种 action 的正向 / 撤销 / 重做

| action | 正向 | 撤销 | 重做 |
|---|---|---|---|
| copy（目标不存在） | 复制 src→dst（临时名落位） | dst 移入 Vault 作 after_image | after_image 移回 dst |
| copy（覆盖） | 旧 dst 移入 Vault 作 before_image，再复制 src→dst | dst 移入 Vault 作 after_image，before_image 移回 dst | dst 移回 before_image 位，after_image 移回 dst |
| move / rename | src→dst（覆盖时旧 dst 先入 Vault） | dst→src，before_image 移回 dst（如有） | 旧 dst 再入 Vault，src→dst |
| delete | src 移入 Vault 作 before_image | before_image 移回 src | src 再移入 Vault |
| mkdir | 建目录 | 删目录（非空则 conflict，说明有外部新增） | 重建目录 |
| rmdir | 删空目录（内容删除是独立 items） | 重建目录 | 再删 |

要点：撤销复制不真删新文件，而是停放进 Vault——既防误删，又让重做零拷贝。
同卷所有 Vault 进出都是改名；跨卷降级时才真复制。

## 五、指针算法

- **新操作**：`parent_id = current_op_id` 建节点；执行成功后事务内
  `current_op_id = 新节点`，并把父节点 `last_child_id` 指向新节点
- **撤销（Ctrl+Z）**：当前节点为空或为 barrier/expired → 放行给 Explorer；
  否则节点置 `undoing`，items 逆序验指纹后执行反向动作，
  成功后事务内节点置 `undone`、`current_op_id = parent_id`
- **重做（Ctrl+Y）**：取当前节点 `last_child_id`（当前为空时取根级最近活跃子节点），
  节点置 `redoing`，items 正序执行，成功后指针前进
- **分支跳转**：目标节点与当前节点求最近公共祖先（LCA）；
  先逐层撤销到 LCA，再逐层重做下去；路径上任一节点 barrier/expired/conflict
  则整段中止并报告卡在哪一层，不做一半
- **外部变更屏障**：Shell 变更通知命中当前节点 items 的路径、且不是自己操作
  抑制窗口内的通知时，插入 `kind='barrier'` 节点并把指针移到它身上；
  Ctrl+Z 在屏障处放行，历史窗口可点开看屏障原因，但不可穿越跳转

祖先链查询（撤销/跳转共用）：

```sql
WITH RECURSIVE anc(id, parent_id, depth) AS (
    SELECT id, parent_id, 0 FROM operations WHERE id = :node_id
    UNION ALL
    SELECT o.id, o.parent_id, a.depth + 1
    FROM operations o JOIN anc a ON o.id = a.parent_id
)
SELECT id, depth FROM anc ORDER BY depth DESC;
```

## 六、冲突检查（撤销/重做/跳转前逐 item 执行）

按期望状态分类，不符合一律停下，不闷头覆盖：

| 检查 | 期望 | 不符处理 |
|---|---|---|
| 目标存在性 | 撤销 copy 时 dst 存在；重做 delete 时 src 存在 | missing → conflict |
| 指纹 | 卷 + FileId + 大小 + 修改时间与记录一致（有哈希再验哈希） | 不一致 → conflict（外部改过） |
| 回位空位 | 撤销 move 时 src 处为空；恢复 before_image 时 dst 已腾空 | 被占用 → conflict |
| Vault 本体 | before/after_image 文件在且大小相符 | 不在 → vault_entries 标 missing，节点 conflict |
| 目录非空 | 撤销 mkdir 时目录为空 | 非空 → conflict，提示外部新增文件 |

用户选项：强制执行 / 跳过该 item（节点转 partially_*）/ 恢复到别的位置 / 取消整段。
选择结果写入 `op_events`。

## 七、执行链路（write-ahead + 清单摄入）

```txt
1. Daemon 预扫描：枚举 items、算指纹、判定覆盖交集、规划 Vault 路径
2. Daemon 事务落库：operations(planned) + items(planned) + vault_entries(reserved)
3. Daemon 先把覆盖交集旧文件移入 Vault（reserved → active），失败则整单中止
4. Daemon 启动 FastCopyEngine，传 op_uuid 与计划清单路径；节点置 running、记 engine_pid
5. 引擎逐文件执行，结果写 JSONL 清单（临时名写完后原子改名）：
   {"type":"begin","op_uuid":"...","engine":"FastCopyEngine","version":1}
   {"type":"item","seq":1,"status":"done","bytes":12345}
   {"type":"item","seq":2,"status":"failed","error_code":"locked"}
   {"type":"end","exit_code":0,"done":1,"failed":1}
6. Daemon 摄入清单：manifest_ingests 幂等登记 → items 状态推进 →
   节点置 applied / partially_applied / failed → 指针前进（同一事务）
7. LocalTransferForm 完成回调经命名管道通知 Daemon 清单路径；
   Daemon 不在线时清单落 inbox 目录，Daemon 启动时扫描补摄入
```

Robocopy 模式同链路：预扫描枚举全部 items 与覆盖交集（只预移真正会被覆盖的），
可撤销模式禁用 `/PURGE`（或把多余文件一并预移）；取消/失败时交集整体回滚；
清单 seq 必须与预扫描一致，出现未知 seq 记审计并标 conflict，不事后补建 items。

## 八、崩溃恢复（Daemon 启动时对账）

扫描状态为 `planned / running / undoing / redoing` 的节点：

| 情形 | 处理 |
|---|---|
| planned 且无 item 动过、文件系统无变化 | 置 cancelled |
| running 且 engine_pid 还活着 | 等它结束，走正常清单摄入 |
| running 且引擎已死、清单文件存在 | 摄入清单，按结果定节点状态 |
| running 且引擎已死、无清单 | 逐 item 探文件系统：与 dst_after 指纹符 → done；与操作前状态符 → failed；都不符 → conflict |
| undoing / redoing 中途崩溃 | 逐 item 探当前状态属于正向还是反向，补齐或回退到一致侧，指针按最终状态修正 |
| vault_entries active 但文件不在 | 标 missing，所属节点 conflict，界面提示 |

对账结论全部写 `op_events`，历史窗口能看到「崩溃恢复」标记。

## 九、Vault 清理与过期

- 触发：保留期 30 天或总量超 20 GiB（`meta` 可配），先到为准
- 顺序：先清不在当前祖先链上的分支备份，再清最旧的；当前链上的最后清
- 清理前预览：将失效的节点数与释放空间，用户确认后执行
- 执行：删 Vault 文件 → `vault_entries` 置 deleted → 所属节点置 expired、
  `undoable=0`；指针在过期节点之后时，撤销到该节点为止

候选查询：

```sql
SELECT * FROM vault_entries
WHERE state = 'active' AND expires_at IS NOT NULL AND expires_at < :now_ms
ORDER BY created_at ASC;
```

## 十、哈希补算队列

- items 落位后，大小 < `hash_threshold_bytes`（默认 64 MiB）的置 `hash_state='pending'`
- 后台低优先级队列限速计算，对象是 Vault 副本或已落位目标，不与复制任务抢 IO
- 算完回填 `hash_*` 并置 done；失败置 failed，不影响撤销（退回元信息指纹判定）

## 十一、P/Invoke 封装面（winsqlite3.dll）

只需核心 API：`sqlite3_open_v2`、`sqlite3_prepare_v2`、`sqlite3_bind_*`、
`sqlite3_step`、`sqlite3_column_*`、`sqlite3_finalize`、`sqlite3_exec`、
`sqlite3_errmsg` / `sqlite3_extended_errcode`、`sqlite3_libversion`、`sqlite3_close_v2`。

- 全程 UTF-8 字节传参；bind 文本用 SQLITE_TRANSIENT（-1）
- 启动探针：校验 DLL 实际加载路径在 System32、记录版本号、
  实测 WAL/外键/busy_timeout；不合格只禁用撤销树
- 备份用 `VACUUM INTO`（核心 SQL，不依赖 backup API 导出）
- 迁移：`PRAGMA user_version` 判版，迁移前先 `VACUUM INTO` 备份，
  迁移脚本逐版递增、事务内执行

## 十二、验收要点（对应状态机）

- [ ] 覆盖粘贴 → 撤销 → 旧文件原样回来；再重做 → 新文件回来
- [ ] 撤销两步后做新操作，旧分支保留，历史窗口点回旧分支状态一致
- [ ] 批量复制中途杀引擎进程，重启对账后节点状态与文件系统一致
- [ ] 外部改动被触及文件后撤销，报 conflict 而不是覆盖
- [ ] Vault 清理后过期节点不可穿越，Ctrl+Z 到此放行
- [ ] 清单重复通知 / inbox 补摄入不重复建节点
- [ ] 桌面粘贴、Win11 多标签粘贴目标判定正确，判定不了时放行
