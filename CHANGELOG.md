# 更新日志（CHANGELOG）

> 仓库：https://github.com/wodeshijiezhilv/ContextToolbox  
> 最新正式版：**[`v1.2.0`](https://github.com/wodeshijiezhilv/ContextToolbox/releases/tag/v1.2.0)**（2026-12-30）  
> 说明：早期含已知 Bug 的 `v1.1.0`、`v1.1.1` Release 与对应 tag 已按发版策略清理删除。

---

## [v1.2.0] — 2026-12-30（暂停/快速取消 + 非同账号分享文本 + 自动更新 302 修复）

- **提交记录**：[`2553b56`](https://github.com/wodeshijiezhilv/ContextToolbox/commit/2553b566667fc24e8f048e10d4d2f38d1359b138) + [`4c2d08f`](https://github.com/wodeshijiezhilv/ContextToolbox/commit/4c2d08f58809299f120e3f64e2802b48c27d2b52)
- **Release 资产**：
  - `ContextToolbox_amd64-Setup.exe`（434,688 B · SHA-256: `dbe6136709314bc4af2515419980a0e87fed5915dfebd04cb1107fda95e9b3c2`）
  - `ContextToolbox-v1.2.0-win64-bin.zip`（SHA-256: `1badec65c578fc5fe5586352bce7ec21ded35644a322287095c7919a804269ab`）
  - `SHA256SUMS.txt`

### 🐛 关键 Bug 修复
- **修复 GitHub Release 自动更新下载 `HTTP 302` 失败（P0）**：
  - 根因：`.NET Framework 4.x` 下 `HttpWebRequest.AllowAutoRedirect = false` 收到 GitHub Release 资产 `HTTP 302 Found`（`Content-Length: 0`）时走 `try` 正常返回而非 `WebException`，导致 `AutoUpdateEngine.DownloadFileSingleAttempt` 写出 0 字节文件、旧版 `v1.1.1` `DownloadSmallWithMirrors` 拿到空 `SHA256SUMS.txt` 报「未找到哈希条目，已拒绝安装」。
  - 修复：[`src/AutoUpdateEngine.cs`](src/AutoUpdateEngine.cs) 在 `DownloadFileSingleAttempt` 的 `try` 分支补齐 `3xx` 重定向跟随并拒绝 0 字节落盘；`DownloadSmallWithMirrors` 拒绝 0 字节正文并自动切换备用镜像；`ParseExpectedSha256` 兼容 UTF-8 BOM 与 `*` 前缀。
  - 说明：已安装 `v1.1.1` 的机器需先手动覆盖一次 `v1.2.0` 安装包，自 `v1.2.0` 起后续在线自动更新可正常无损升级。
- **修复 v1.2.0 传输与分享自查缺陷（P1）**：
  - **OneDrive 非同账号 `CTB-SHARE1:` 免登录接收**：[`src/LargeFileTransferEngine.cs`](src/LargeFileTransferEngine.cs) `DownloadAndMergeItem` 仅在本机已绑定 OneDrive 或清单缺 URL 时才调用 Graph 刷新直链，刷新失败时自动回退清单内预签名 `DownloadUrl`，避免未登录好友直接报「尚未绑定 OneDrive 账号」；外部分享导入清空 `RemoteManifestId/RemoteFolderId`，防止误删发送方云端副本。
  - **全通道快速取消与流式暂停闭环**：[`src/LargeFileTransferEngine.cs`](src/LargeFileTransferEngine.cs) 将 `UploadPartToWebDav` 的 `GetResponse()` 纳入 `TransferControls.Track`，并将 `UploadPartToOneDrive` 升级为 256 KB 流式推送 + `Track` + `WaitPause` + 3 次可取消重试；[`src/LargeFileTransferForm.cs`](src/LargeFileTransferForm.cs) 单独捕获取消事件，手动中止时安静重置状态栏（不再弹出红色错误窗），暂停时明确更新状态提示，收件箱底栏按钮收紧避免 `MinimumSize(760, 580)` 重叠，剪贴板导入菜单文案补齐 `CTB-SHARE1` 标识。
  - **预设模板脱敏**：[`src/CloudAccountEngine.cs`](src/CloudAccountEngine.cs) InfiniCLOUD 默认 URL 改为 `https://<你的服务器名>.infini-cloud.net/dav/ContextToolbox/` 通用占位符。

### ✨ 新增功能
- **快速取消**：[`src/LargeFileTransferEngine.cs`](src/LargeFileTransferEngine.cs) 新增 `TransferControls.Track()`，令牌取消即 `HttpWebRequest.Abort()`，阻塞的 `GetResponse/Read/Write` 立即中断；重试退避改 `SleepCancellable` 分片检查，贯通探测/单流/分段下载与 WebDAV/OneDrive/GDrive/S3 上传。
- **暂停/继续**：`ManualResetEventSlim pauseGate` 贯通 `MultiThreadHttpDownloader`、`CloudChunkTransferEngine.UploadPartStreamingEx`（本地/S3/WebDAV/OneDrive/GDrive）、`CloudDeviceInboxEngine.DownloadAndMergeItem`；设备直传发送/接收页新增「⏸ 暂停 / ▶ 继续」按钮，开始/结束/取消自动复位。已下载分卷保留在 `_parts_*`，`.tbpart` 可续传跳过。
- **非同账号分享（最小链路）**：新增 `TransferShareText`（`CTB-SHARE1:` + 清单 JSON Base64）。发送页「📋 复制分享文本发给朋友」，接收页剪贴板导入自动识别并提示通道授权差异：S3 / OneDrive 预签名直链可免登录直下；GDrive / WebDAV 直链如需授权，确认框已明确提示。未引入 croc 二进制与 S3 6 位取件码索引，后续实测再评估。

### ✅ 自动化自测
- [`tests/SelfTestRunner.cs`](tests/SelfTestRunner.cs) 扩展至 **8 项**（新增第 7 项 `CTB-SHARE1` + 暂停/取消闸门、第 8 项 `AutoUpdateEngine` 本地回环 `302 -> 200` 下载跟随 + `SHA256SUMS` BOM/`*` 解析）；`Run-SelfTests.ps1` **8/8 通过**（含 BOM/CRLF 与 `/warnaserror+` 零警告）。

---

## [v1.1.2] — 2026-12-29（稳定性、交互与性能修复版）

- **提交记录**：[`368acb1`](https://github.com/wodeshijiezhilv/ContextToolbox/commit/368acb1ac6bb0bf1ae4eb82369fab819d228b3a0)（14 files changed, +1055 / -189）
- **Windows CI**：run [`52557364614`](https://github.com/wodeshijiezhilv/ContextToolbox/actions/runs/52557364614) → **`completed / success`（57s）**
- **Release 资产**：
  - `ContextToolbox_amd64-Setup.exe`（430,592 B · SHA-256: `984169d53c08ed3bc22d3c7ce04e459cb61b447e7602ad57f916db6a8eb4efd7`）
  - `ContextToolbox-v1.1.2-win64-bin.zip`（SHA-256: `d883cc20e96ae717a064290f0bd5d38037af10ffabbec414ac948c4d55f8852b`）
  - `SHA256SUMS.txt`

### 🐛 关键 Bug 修复
- **修复 OneDrive API 设备互见与收件箱拉取失败（P0）**：
  - 根因：`.NET Framework 4.x` 下 `HttpWebRequest.AllowAutoRedirect = false` 收到 Microsoft Graph `/content` 的 `HTTP 302 Found` 时会走正常返回分支（返回 0 字节正文），而原 `HttpSend` 只在 `catch (WebException)` 中处理 `3xx` 跨源重定向，导致 `302` 逻辑失效。
  - 修复：[`src/CloudAccountEngine.cs`](src/CloudAccountEngine.cs) 在 `try` 正常返回分支中第一时间跟随 `300..399` 的 `Location` 并在跨源重定向时剥离 `Authorization` 头；[`src/LargeFileTransferEngine.cs`](src/LargeFileTransferEngine.cs) 为 OneDrive 设备名片拉取补充诊断日志；[`src/LargeFileTransferForm.cs`](src/LargeFileTransferForm.cs) 点击「🔄 刷新设备」时先补报一次本机名片。
  - 回归防护：[`tests/SelfTestRunner.cs`](tests/SelfTestRunner.cs) 新增第 6 项本地回环 `TcpListener` 单测，覆盖 `302 Found` 跨源跳转与 `Authorization` 头剥离（自测扩展至 **6/6**）。
- **修复 F10 唤起控制中心延迟与连按多开（P0）**：
  - [`src/Program.cs`](src/Program.cs)：`--center` 入口新增 `Local\ContextToolbox_MainCenter_SingleInstance` 单实例 `Mutex`，已有实例运行或启动中时直接前置唤醒并退出。
  - [`src/TransferDaemon.cs`](src/TransferDaemon.cs)：`ToggleControlCenter()` 增加 320 ms 防抖与 3.5 s 启动空窗期保护。
  - [`src/MainCenterForm.cs`](src/MainCenterForm.cs)：将重控件 `ProxyHubControl` 改为切到「代理与资源中心」页签时按需懒加载，缩短冷启动耗时。
- **修复切 V2rayN 节点 / 瞬断网后接收任务被永久跳过（P1）**：
  - [`src/TransferDaemon.cs`](src/TransferDaemon.cs)：`CloudInboxSyncLoop` 取消 `retryCounts >= 3` 后永久跳过的逻辑，改为 **30s → 90s → 5 分钟冷却并重置计数**，网络恢复后自动重拉。
  - [`src/LargeFileTransferEngine.cs`](src/LargeFileTransferEngine.cs)：`RangeDownloader` 的单流与分段下载补齐瞬断重试、自动重探当前活跃代理及按已写字节 `Range` 断点续传。
- **修复云端收件箱每 2.5s 自动刷新清空选中行（P1）**：
  - [`src/LargeFileTransferForm.cs`](src/LargeFileTransferForm.cs)：`RenderInboxList()` 升级为数据签名防重绘（无变化不重建），有变化时按 `TransferId` 保留选中项与滚动位置。
  - [`src/LargeFileTransferEngine.cs`](src/LargeFileTransferEngine.cs) & [`src/LargeFileTransferForm.cs`](src/LargeFileTransferForm.cs)：新增 `DeviceInboxStatusFile.RemoveRecord(...)`，支持直接移除已清理云端副本的纯本地历史记录（不动桌面落盘文件）；同步放宽收件箱两处微裁切文案（`收完自动清理云端副本（省空间）` 与 `收件箱目录:`）。
- **修复账号与同步页多项交互问题（P1）**：
  - [`src/CloudAccountEngine.cs`](src/CloudAccountEngine.cs)：新增 `ProviderBrokers`，按网盘渠道独立存取各自的 Auth 中转地址，不再跨渠道串用。
  - [`src/CloudSyncControl.cs`](src/CloudSyncControl.cs)：Auth 中转输入框右侧新增 **「👁 显示 / 🙈 隐藏」** 切换按钮（默认掩码）；账号状态显式标注渠道名与认证模式（`[直连]` / `[中转]`）；切换渠道时清理上一渠道残留提示；修复中转地址为空时点「🔑 中转登录」误跳直连弹窗并补齐「🗑 清空已存凭据」按钮；加宽按钮消除文字截断。
  - [`src/SettingsForm.cs`](src/SettingsForm.cs)：移除第 6 页「🔑 配置同步与账号」底栏重复的「🔗 测试当前渠道」按钮，统一保留同步渠道右侧内联「🔗 测试」按钮。

### ✨ 体验与性能增强
- **Google Drive 上传提速**：[`src/LargeFileTransferEngine.cs`](src/LargeFileTransferEngine.cs) 分块由 4 MB 升至 **16 MB** 并关闭写缓冲改 256 KB 流式推送（目录创建加锁防重复）；[`src/LargeFileTransferForm.cs`](src/LargeFileTransferForm.cs) 大文件多卷启用 **最多 3 线程并发上传**并实时显示聚合速率。
- **代理启动器去硬编码重构**：[`src/ProxyHubControl.cs`](src/ProxyHubControl.cs) & [`src/ProxyLauncherEngine.cs`](src/ProxyLauncherEngine.cs) 移除 `Antigravity` / `OpenCode` 两个硬编码大按钮，主条收敛为单行（**「📂 选择 EXE 走代理」** + **「📋 代理程序清单…」** + SubProbe / 右键管理 / 重新探测）；新增 `ProxyAppsManagerForm` 管理面板（程序名称、路径、模式/附加参数、状态），支持**双击直接复制路径**、一键代理启动、增删改、一键扫描本机常见工具，持久化至 `proxy_hub.json` 随云同步跨机迁移。

### 📋 文档与后续规划
- 新增 `v1.2.0` 规划（[OPTIMIZATION_PLAN.md §11](OPTIMIZATION_PLAN.md)）：面向他人的口令传输（`croc` 实时 P2P 口令直传 + S3 6 位异步取件码）。

---

## [v1.1.1] — 2026-12-29（已由 v1.1.2 替代并清理远端旧版）

- **提交记录**：
  - [`825ef27`](https://github.com/wodeshijiezhilv/ContextToolbox/commit/825ef27b04a8992c263645fc54a5c0ddf22c6fe3) — `feat(v1.1.1)`（21 files changed, +5015 / -832）
  - [`033716a`](https://github.com/wodeshijiezhilv/ContextToolbox/commit/033716a4dc71d95e9d19c15416df62b84922572c) — `chore(release)`（8 files changed, +140 / -48，CI run [`52511140249`](https://github.com/wodeshijiezhilv/ContextToolbox/actions/runs/52511140249) `success`）

### ✨ 新增与重构
- **同账号零干预设备直传**：基于云端 `_devices/` 名片（`MachineGuid` 确定性 `DeviceId` 防升级重复）与 `_manifests/` 清单，打通 Google Drive / OneDrive API、多服务商 WebDAV（InfiniCLOUD / 坚果云 / Alist / Nextcloud / 自定义）、OneDrive 本地同步盘与 S3 桶；≤100 MB 小文件原样零复制直传，大文件自动分包；托盘守护 15 秒后台静默拉取、校验 SHA-256、合并落盘并支持 `SHChangeNotify` 即时刷新桌面。
- **免域名直连 OAuth 2.0 授权向导**：新增本地回环 `127.0.0.1:0` PKCE 直连授权（`DirectOAuthLoginDialog`），支持 Google Drive / OneDrive / Dropbox 免域名、免管理员、零 CF Worker 绑定。
- **统一设置重构与搜索直达**：设置窗改为 `Sizable` + 6 页 `AutoScroll`，区分「☁ 云分享 (S3)」与「🔑 配置同步与账号」；`config.enc` 导入/导出收口至第 6 页独立卡片；保存流程拆分为 4 个异常隔离步骤；控制中心顶栏移除冗余徽标，居中放置紧凑搜索框（~6 字宽度，回车直达并高亮对应控件，共 **43 项**精确搜索索引）。
- **右键菜单二级分层瘦身**：[`src/UiControls.cs`](src/UiControls.cs) 新增 `AddSubGroup(...)`，高频动作留第一层，其余按功能归入子菜单（文件 14→8 项、文件夹 13→7 项、空白处 11→5 项），移除硬编码 `Altare` 字样。
- **修复总览 4 卡片底部按钮裁切**：补齐 `CreateOverviewCard` 初始尺寸 `Size(480, 238)`。

### 🔒 安全与工程卫生加固
- **修复 DPAPI fail-open 漏洞（P0）**：[`src/CloudAccountEngine.cs`](src/CloudAccountEngine.cs) `DpapiHelper.Protect` 加密失败时记录 `DiagnosticLog.Error` 并抛出 `CryptographicException` 中止保存，杜绝明文落盘。
- **打包前自测门禁 + Windows 双构建 CI**：[`Build-Setup.ps1`](Build-Setup.ps1) 启用 `/warn:4 /warnaserror+` 并在打包前强制运行 [`tests/Run-SelfTests.ps1`](tests/Run-SelfTests.ps1)；统一 `csc.exe`、自测脚本与 [`ContextToolbox.csproj`](ContextToolbox.csproj) 的 8 项程序集引用；新增 [`.github/workflows/ci.yml`](.github/workflows/ci.yml) 双构建校验。
- **编码卫生与诊断日志**：全仓清零 7 个 `CS0649` 警告与缺失 BOM，新增 [`.editorconfig`](.editorconfig) 约束 `utf-8-bom + crlf`；[`fix-bom.ps1`](fix-bom.ps1) 排除 `bin/obj/dist/backups`；[`src/ToolboxConfig.cs`](src/ToolboxConfig.cs) 新增线程安全 `DiagnosticLog`（写入 `logs\diag_yyyyMMdd.log`），并为 DPAPI、云账号加载（`.bak` 回退）、升级前备份、IDM 刷新直链、4 通道清单解析与云端清理补齐日志。
- **仓库清理**：[`.gitignore`](.gitignore) 补充 `bin/`、`obj/`、`bak_*/`；[`Build-Setup.ps1`](Build-Setup.ps1) 不再往仓库根目录输出重复 `ContextToolbox_amd64-Setup.exe`；迁移旧备份 `bak_20261229_1740_onedrive_guide/` 至已忽略的 `backups/`。

---

## [v1.1.0] — 2026-12-29（已清理远端旧版）

- **提交记录**：[`4ea62f6`](https://github.com/wodeshijiezhilv/ContextToolbox/commit/4ea62f64408a3744c08a8b4f3479edef119213ec)、[`e5ac940`](https://github.com/wodeshijiezhilv/ContextToolbox/commit/e5ac940175ad873cacd461e7953d9aadd374c262)
- 新增超大文件零压缩流式切片与多通道分包直传底座（`.tbmanifest.json`、IDM 批量入队、内置 4~16 线程 HTTP `Range` 下载、自动校验合并）。
- 撤销树补齐 `Ctrl+Y` 重做、外部变更 `barrier` 屏障节点、冲突「恢复到别的位置」四选弹窗，并修复 `HasUndoableNodeCached` 键名错写 Bug。
- 移除内置个人 Auth Broker 地址并脱敏公开设计文档，非便携模式新建密钥路径收敛至 `%LOCALAPPDATA%\ContextToolbox\secrets.local.json`。

---

## [v1.0.0] — 2026-12-29

- **提交记录**：[`df3441f`](https://github.com/wodeshijiezhilv/ContextToolbox/commit/df3441f9b747c798d7c2bceb8734b34f14741ff3)
- 首个开源正式版：包含 FastCopy 本地双泳道引擎、SQLite 持久化撤销树、多云商 S3 管理、Unlocker 零驱动解锁、ClipGuard 剪贴板守护、ProxyHub 智能代理与资源下载中心、多网盘加密云同步、`AutoUpdateEngine` GitHub 自动联网更新与就地无损升级安装器。
