# 右键菜单工具箱（ContextToolbox）项目审查与优化清单

> 记录日期：2026-12-27  
> 适用范围：`右键菜单工具箱`（参考同级历史项目 `../DIY右键菜单/Fastcopy` 与 `../DIY右键菜单/Altare视频分享`）

---

## 一、核心功能缺口（高优先级 · 架构与产品体验）

### 1. 补回 Fastcopy 独立前台传输界面（参考 `../DIY右键菜单/Fastcopy/FastCopyGUI.cs`）
- **现状问题**：
  - 云端上传保留了独立前台窗口 [`UploadForm.cs`](src/UploadForm.cs)（支持实时进度、压缩选项、以及一键「⬇ 转入后台队列」）。
  - 但本地极速复制/移动（`--local-copy`、`--local-move`、`Alt+V`）在 [`Program.cs`](src/Program.cs#L165-L178) 和 [`TransferDaemon.cs`](src/TransferDaemon.cs#L317-L335) 中仅能静默投递到后台 `LocalLane` 并弹一个托盘气泡，**缺失了原版 `FastCopyGUI.cs`（`ModernProgressWindow`）的即时前台传输界面**，用户无法直观看到源/目标路径、速率/已用/剩余时间卡片、当前处理文件状态行、暂停/继续/取消、完成后自动关闭倒计时以及折叠日志抽屉。
  - 原版 [`HotkeyListener.cs`](../DIY右键菜单/Fastcopy/HotkeyListener.cs) 中的 `Ctrl+C / Ctrl+X 联动记录（实验性）` 与托盘快捷“自动关闭秒数”配置也尚未迁入。
- **优化方案**：
  - [x] 新增 [`LocalTransferForm.cs`](src/LocalTransferForm.cs)（与 [`UploadForm.cs`](src/UploadForm.cs) 对齐的紧凑传输窗），包含：
    - 源路径 / 目标路径卡片、平滑进度条、百分比、已传输/总大小、文件数；
    - 三联统计卡片（传输速度、已用时间、预计剩余）；
    - 当前文件状态行卡片 + 可折叠深色日志面板（出错自动展开、复制日志、打开日志目录）；
    - 暂停 / 继续 / 取消、`完成后自动关闭 N 秒`、以及 **「🫥 后台静默」** 按钮；通过 `FASTCOPY_PROGRESS_FILE` 与 `FASTCOPY_EVENT_PREFIX` 与后台泳道完全隔离。
  - [x] 在设置与总览中提供本地传输模式开关（`LocalUseFgWindow`）：**「复制 / 移动时弹出独立紧凑进度窗（默认）」 / 「取消则后台静默排队」**。
  - [ ] 评估按需迁回「`Ctrl+C / Ctrl+X` 联动记录（实验性）」开关。

### 2. 新增「功能总览」首页 & 真正的模块化开关体验
- **现状问题**：
  - 在 [`ToolboxConfig.cs`](src/ToolboxConfig.cs#L167-L176) 中，首次运行默认把 4 个模块（`EnableFastCopy`、`EnableAltare`、`EnableUnlocker`、`EnableQuickTools`）全部开启。
  - 控制中心 [`MainCenterForm.cs`](src/MainCenterForm.cs) 缺少一个直观的**功能总览页**：不管用户是否禁用某个模块，4 个页签、顶部 `Altare：尚未配置密钥` 徽标、以及队列界面左/右双泳道卡片都会一直展示；直接拖文件打开主程序（[`Program.cs`](src/Program.cs#L223-L228)）还会强制引导配置云端密钥，对**只想用 FastCopy / Unlocker 而不用云盘的用户**不够友好。
- **优化方案**：
  - [x] 在控制中心新增 **「🏠 功能总览」** 首页（[`MainCenterForm.cs`](src/MainCenterForm.cs)）：
    - 一屏展示各核心模块卡片：**本地极速传输（FastCopy）**、**云端分享与压缩**、**文件占用解锁（Unlocker）**、**剪贴板监控与 UU 断环（ClipGuard）** + **快捷工具（复制路径 / 校验码）**；
    - 每张卡片直观显示：**启用开关（实时保存、刷新 HKCU 右键菜单并重载守护）**、**当前就绪状态**、以及**快捷入口**；
    - **按开关动态裁剪 UI**（`SyncModuleVisibility`）：关闭云端模块时自动隐藏 `☁ 云端存储管理` 页签、消除顶部未配置密钥提示，拖文件进程序也不再强制要求云端登录；关闭 FastCopy 时自动隐藏本地历史页签。

### 3. 云存储去“Altare 单一绑定”，支持通用 S3 兼容服务商（如甲骨文云 Oracle Cloud）
- **现状问题**：
  - 目前 [`ToolboxConfig.cs`](src/ToolboxConfig.cs#L17)、[`S3Client.cs`](src/S3Client.cs)、[`SettingsForm.cs`](src/SettingsForm.cs#L430-L470) 和 [`MainCenterForm.cs`](src/MainCenterForm.cs) 强绑定 Altare U3：
    - 默认 Endpoint 写死 `https://u3.altare.global`，配额条写死 `10 GB`（`FreeQuotaBytes`），UI 文案全称“Altare”；
    - [`S3Client.cs`](src/S3Client.cs#L118-L125) 仅支持 Path-Style URL（`endpoint/bucket/key`），缺少 Virtual-Hosted-Style（`bucket.endpoint/key`）切换；
    - 上传键名写死 `d{days}/...` 前缀与“到期自动删除”提示（甲骨文云 OCI Object Storage、Cloudflare R2、AWS S3、MinIO 等若未手工在桶控制台配置生命周期规则，文件并不会自动过期，且甲骨文云免费层配额、区域 Endpoint 格式与 Altare 不同）。
- **优化方案**：
  - [x] 在云端设置页加入 **「云服务商预设」**（[`ToolboxConfig.cs`](src/ToolboxConfig.cs) `CloudProviders` & [`SettingsForm.cs`](src/SettingsForm.cs)）：
    - `Altare U3`（自动填充默认 Endpoint、10GB 配额、生命周期前缀提示）
    - `Oracle Cloud 甲骨文云（S3 兼容 · 20GB 免费）`（提示 `<命名空间>.compat.objectstorage.<区域>.oraclecloud.com`、20GB 配额、永久保留或配置生命周期提示）
    - `Cloudflare R2` / `AWS S3 / 阿里云 OSS / 腾讯云 COS` / `MinIO / 自建 S3 兼容存储`
  - [x] 增加 **寻址风格开关**（`Path-Style` / `Virtual-Hosted-Style`），并在 [`S3Client.cs`](src/S3Client.cs) 的请求签名与预签名链接生成中统一支持。
  - [x] 增加 **配额上限可配置 / `0 = 不限制` 隐藏配额条** 选项，避免第三方桶误报 10GB 已满。
  - [x] 保留策略增加 **「永久保留 (`keep/`)」**（`DefaultDays = 0`），并更新上传窗与云端管理筛选项。
  - [x] 将界面与配置中的硬编码 `Altare` 字样抽象为当前服务商名称 / 通用 S3 对象存储。

---

## 二、可靠性与隐蔽 Bug 修复

- [x] **修复保存设置后热重载命令可能被进程退出截断**  
  [`SettingsForm.cs`](src/SettingsForm.cs#L619) 在 `OnSaveClick` 中改为当守护进程运行时同步发送 `reload_config`，避免 `--settings` 独立进程退出截断发送。
- [x] **修复 Windows 资源管理器多选文件右键并发启动 N 个进程的问题**  
  [`Program.cs`](src/Program.cs) 新增 `CoalesceExplorerMultiSelect`（命名互斥锁 + 220ms 短窗合批），将多选触发的多进程合并为单批任务。
- [x] **修复 `TransferDaemon.WriteLog` 多线程并发写入冲突与跨天日志不轮转**  
  [`TransferDaemon.cs`](src/TransferDaemon.cs) 已为 `WriteLog` 添加 `_logLock` 并发锁并按当前日期动态生成日志路径。
- [x] **配置文件落盘改为原子替换**  
  [`ToolboxConfig.cs`](src/ToolboxConfig.cs) 新增 `AtomicFileStore`，`ToolboxSettings`、`HistoryStore`、`TransferQueueStore` 均改用 `File.Replace`（支持 `.bak` 回退读取）。
- [x] **修复本地暂停信号竞态 & 云端暂停污染速率/ETA**  
  - [`TransferDaemon.cs`](src/TransferDaemon.cs) 在 `ExecuteLocalTask` 启动引擎循环内持续检查 `_queue.LocalPaused` 并补发暂停信号；
  - [`TransferDaemon.cs`](src/TransferDaemon.cs) 与 [`UploadForm.cs`](src/UploadForm.cs) 的上传计时器在暂停时停止、恢复时续跑，速率与 ETA 不再受暂停时间污染。
- [x] **修复 `Program.cs` 参数解析忽略以 `-` 开头的文件路径**  
  [`Program.cs`](src/Program.cs) 已支持 `--` 分隔符及 `File.Exists`/`Directory.Exists` 路径兜底。
- [x] **修复 `cloudflare-worker/worker.js` 异常处理、路径限制与缓存头**  
  [`cloudflare-worker/worker.js`](cloudflare-worker/worker.js) 已增加 `safeDecodeKey`（校验 `d\d+/` 与 `keep/` 前缀并防路径遍历、`decodeURIComponent` 异常处理），以及仅在 `upstream.ok` 时缓存。
- [x] **修复 `ClipGuard` 对非文本剪贴板误触发文本断环**  
  [`engines/ClipGuard.cs`](engines/ClipGuard.cs) 已在 `string.IsNullOrEmpty(uni)` 时提前返回，不再把非文本剪贴板当成空字符串断环覆盖。

---

## 三、性能、UI 与资源管理优化

- [x] **优化 `MainCenterForm` 队列轮询机制，消除 550ms 全量读盘与界面闪烁**  
  [`MainCenterForm.cs`](src/MainCenterForm.cs) 已改为比对 `transfer_queue.json` 时间戳+大小跳过无效读盘，并在列表行序未变时按 `TaskId` 就地增量刷新（同时在 `TransferDaemon.UpdateTrayUi` 中去重托盘刷新）。
- [x] **修复主界面双泳道顶部卡片缩放不对称问题**  
  [`MainCenterForm.cs`](src/MainCenterForm.cs) 已改用 50%/50% 两列 `TableLayoutPanel` 并完善控件 `Anchor`，窗口缩放/最大化时左右始终对称。
- [x] **`ClipGuard` 从 300ms 轮询升级为事件驱动（0% 空闲 CPU）**  
  [`ClipGuard.cs`](engines/ClipGuard.cs) 已改用 Win32 `AddClipboardFormatListener`（`WM_CLIPBOARDUPDATE`）+ 120ms 防抖，支持 `--parent-pid` 随父进程退出，[`TransferDaemon.cs`](src/TransferDaemon.cs) 也支持 `ClipGuard` 异常退出后自动拉起。
- [x] **加速云端列表缺失原文件名的 `HEAD` 回溯**  
  [`MainCenterForm.cs`](src/MainCenterForm.cs) 已将最多 40 次串行 `HeadOrigFileName` 改为最多 5 线程并发池。
- [x] **升级现代文件夹选择框、输入框占位提示 & 缓存 GDI+ 字体/图标句柄**  
  - [`UiControls.cs`](src/UiControls.cs) `FolderPicker.PickFolder` 已升级为 COM `IFileOpenDialog`（`FOS_PICKFOLDERS`）并保留旧版回退，新增 `SetPlaceholder` 并在主界面搜索/目标框启用；
  - `UiTheme` 已缓存 `Font` 与 `Icon` 实例。

---

## 四、Unlocker 与 FFmpeg 细节增强

- [x] **Unlocker 大目录扫描与目录句柄盲区**  
  - [`UnlockerEngine.cs`](src/UnlockerEngine.cs) 将目录扫描上限提升至 2000，记录截断状态并透传 Restart Manager 错误码；
  - [`UnlockerForm.cs`](src/UnlockerForm.cs) 在 0 文件锁时补充目录工作路径（CWD）提示，且删除前若存在未勾选系统关键进程会先二次确认。
- [x] **FFmpeg 压缩兼容性与临时文件清理**  
  - [`FfmpegCompressor.cs`](src/FfmpegCompressor.cs) 通过解析输入流编码信息，仅在原 `.mp4` 已是兼容的 `h264 + yuv420p` 且压缩变大时才回退原文件；
  - 为 `suspended` 状态补齐锁同步，并在压缩启动时清理超过 24 小时的残留 `cmp_*.mp4` 临时文件。

---

## 五、工程化、安全性与构建分发

- [ ] **重构 `Build-Setup.ps1` 与 `Install-Toolbox.ps1` 构建流**  
  - 合并两处重复的 `csc.exe` 编译命令为统一构建脚本，避免编译产物或 `hardware.json` 等初始化逻辑漂移；
  - 改进 `ContextToolbox-Setup.exe`：将预编译压缩后的 `dist\*.exe` 打入安装器，提供一键 GUI / 静默安装，不再把全套 `.cs` 源码嵌进安装包并依赖目标机现场调用 `csc.exe` 与交互式 `.bat` 菜单。
- [ ] **统一项目命名与独立运行时状态路径**  
  - 清理遗留命名与路径依赖：例如 `%TEMP%\AltareVideoShare`、[`ClipProbe.cs`](engines/ClipProbe.cs#L154) 注释提示中的 `FastCopyHotkey.exe`、以及 `FastCopyEngine` 与 `TransferDaemon` 共用的 `%LOCALAPPDATA%\FastCopyLite\progress.json`（建议通过参数或专属目录隔离，避免与旧版 `FastCopyLite` 冲突）。
- [ ] **大型单文件拆分与核心模块自测**  
  - 将超过千行的 [`MainCenterForm.cs`](src/MainCenterForm.cs)、[`TransferDaemon.cs`](src/TransferDaemon.cs)、[`FastCopyEngine.cs`](engines/FastCopyEngine.cs) 按功能模块/Tab 页签拆分为独立文件，并补充 `.csproj` 方便 IDE 导航；
  - 为 `ConfigCrypto`、`S3Client` 签名、队列持久化与 `ClipGuard` 规则增加轻量的 `csc.exe` 可运行自测套件。
- [ ] **本机密钥文件加固**  
  - 在不依赖旧版 `D:\altare-video-share\config.json` 互通的机器上，对 `%LOCALAPPDATA%\ContextToolbox\secrets.local.json` 使用 Windows DPAPI（`ProtectedData.Protect`）加密保存。
