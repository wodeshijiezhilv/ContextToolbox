# 右键菜单工具箱（ContextToolbox）项目审查与优化清单

> 记录日期：2026-12-27（最近审查更新：2026-12-29）  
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
  - [x] 迁回并升级「`Ctrl+C / Ctrl+X / Ctrl+V / Ctrl+Z` 资源管理器智能接管」开关（已通过 [`ExplorerShortcutHook.cs`](src/ExplorerShortcutHook.cs) 落地并适配远程桌面注入键与编辑框放行）。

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
  - [x] 改进 `ContextToolbox_amd64-Setup.exe` / `dist\右键工具箱.exe`：已改为将预编译压缩后的 `dist\*.exe` 打入单文件 GUI 自解压安装器，不再嵌入 `.cs` 源码或依赖目标机 `csc.exe`。
  - [ ] 合并两处重复的 `csc.exe` 编译命令为统一构建脚本，避免编译参数、引用 DLL 或 `hardware.json` 等初始化逻辑漂移。
- [ ] **统一项目命名与独立运行时状态路径**  
  - 清理遗留命名与路径依赖：例如 `%TEMP%\AltareVideoShare`、[`ClipProbe.cs`](engines/ClipProbe.cs#L154) 注释提示中的 `FastCopyHotkey.exe`、以及 `FastCopyEngine` 与 `TransferDaemon` 共用的 `%LOCALAPPDATA%\FastCopyLite\progress.json`（建议通过参数或专属目录隔离，避免与旧版 `FastCopyLite` 冲突）。
- [ ] **大型单文件拆分与核心模块自测**  
  - 将超过千行的 [`MainCenterForm.cs`](src/MainCenterForm.cs)、[`TransferDaemon.cs`](src/TransferDaemon.cs)、[`FastCopyEngine.cs`](engines/FastCopyEngine.cs) 按功能模块/Tab 页签拆分为独立文件，并补充 `.csproj` 方便 IDE 导航；
  - 为 `ConfigCrypto`、`S3Client` 签名、队列持久化与 `ClipGuard` 规则增加轻量的 `csc.exe` 可运行自测套件。
- [ ] **本机密钥文件加固**  
  - 对本机云端账号凭据、WebDAV 密码与同步口令使用 Windows DPAPI（`crypt32.dll CryptProtectData`）加密保存（见 `src\CloudAccountEngine.cs`）；对 `%LOCALAPPDATA%\ContextToolbox\secrets.local.json` 在非旧版 `D:\altare-video-share\config.json` 兼容场景下逐步收敛。
- [x] **补齐 `config.enc` 导入入口 & 云端账号登录体系（2026-12-29 落地）**  
  - 在 `SettingsForm` 导出旁补齐 **「📥 导入 config.enc」**，并在 `ExportEncDialog` 中支持预显路径与自定义另存路径；
  - 修复 `UnlockForm` 解锁逻辑（调用 `AppConfig.ImportSecretFromBytes`），完整还原 `ProviderProfiles` 多服务商档案（Altare / 甲骨文 / R2 / S3 / MinIO）且支持覆盖前二次确认；
  - 对齐 `自定义截图` (`services/cloud_backup.py`)，在 `ProxyHubControl` / `V2rayNSyncEngine` 引入 **Cloudflare Auth Broker（自建 OAuth 中转服务，地址由用户自行填写、不随源码公开）OAuth 账号绑定（OneDrive / Google Drive / 百度网盘 / Dropbox）**、**DPAPI 加密凭据落盘** 与 **时间戳多版本备份列表（查看 / 恢复 / 删除）**，并为还原操作在 `backups\` 写回滚快照。

---

## 六、GitHub 自动联网更新 & 无损覆盖升级（2026-12-29 新增 · 高优先级）

### 1. 修复「手动运行安装器升级导致配置被清空/丢失」问题（Bug）
- **根因定位**：
  1. **双模式安装路径分裂**：单文件安装器（`ContextToolbox_amd64-Setup.exe` / `dist\右键工具箱.exe`）默认创建便携目录（如 `D:\右键工具箱` + `portable.marker`），读写 `data\` 与 `config\`；而 [`一键安装.bat`](一键安装.bat)（[`Install-Toolbox.ps1`](Install-Toolbox.ps1)）安装到 `%LOCALAPPDATA%\ContextToolbox\bin\`（无 `portable.marker`），读写 `%LOCALAPPDATA%\ContextToolbox\`。手动升级若混用两种方式或未选回原目录，注册表与自启切到新路径，原有配置不会迁移，表现为“升级后配置全清空”。
  2. **安装器缺少就地升级识别与保护**：[`Build-Setup.ps1`](Build-Setup.ps1) 内嵌的 `SetupWizardForm` 每次固定默认 `D:\右键工具箱`，不反查已安装的 `ContextToolbox.exe` 路径；升级前未自动备份现有配置，且直接 `Process.Kill()` 强杀进程存在配置/SQLite 写盘中断风险。
- **修复清单**：
  - [x] 安装向导启动时自动读取当前已安装路径（检查 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\ContextToolboxDaemon` 与右键菜单注册表及 `%LOCALAPPDATA%\ContextToolbox\bin`），命中时自动进入 **「就地无损升级」** 模式并预填原目录（可手动更改）。
  - [x] 升级模式严格**仅覆盖二进制与文档**（`ContextToolbox.exe`、`FastCopyEngine.exe`、`ClipGuard.exe`、`ClipProbe.exe`、`icon.ico`、`README.md`），严禁触碰或清空 `config\`、`data\`、`modules\`、`logs\`、`backups\` 与 `portable.marker`（且升级 `%LOCALAPPDATA%\...\bin` 时不误写 `portable.marker`）。
  - [x] 检测到跨模式切换（如原在 `%LOCALAPPDATA%\ContextToolbox`，新装到便携目录）时，支持勾选一键迁移既有 `settings.json`、`proxy_hub.json`、`cloud_accounts.json`、`secrets.local.json`、`toolbox_audit.db`、`undo_tree.db` 及 `modules\`。
  - [x] 停止旧守护前先通过 `--quit-daemon` 与命名管道发 4 字节长度前缀优雅退出指令（等待 2s 落盘完成），超时后再兜底结束进程；覆盖前自动把当前配置备份一份到 `backups\pre_upgrade_时间戳\`。

### 2. 新增 GitHub Release 自动联网检查更新 & 一键热覆盖升级
- **目标体验**：工具箱开源发布至 GitHub 后，所有已安装机器可自动检测新版本、查看更新日志、下载校验并自动无损覆盖升级（全程保留全部配置、云端密钥、OAuth 账号、台账与已下载组件）。
- **设计清单**：
  - [x] **统一版本号与发版产物**：在 [`AutoUpdateEngine.cs`](src/AutoUpdateEngine.cs) 定义语义化版本号常量（当前 `AppVersionInfo.Version = "1.1.0"`，同步写入 `[assembly: AssemblyVersion]` / `[assembly: AssemblyFileVersion]`）；[`Build-Setup.ps1`](Build-Setup.ps1) 打包时同时产出 `ContextToolbox-vX.Y.Z-win64-bin.zip`（纯二进制更新包）、`ContextToolbox_amd64-Setup.exe` / `dist\右键工具箱.exe` 与 `SHA256SUMS.txt`。
  - [x] **联网检查更新引擎（[`AutoUpdateEngine.cs`](src/AutoUpdateEngine.cs)）**：
    - 请求 GitHub Releases API（`https://api.github.com/repos/wodeshijiezhilv/ContextToolbox/releases/latest`）比对版本号，解析 `tag_name`、更新说明（`body`）与资产下载直链；
    - 网络容错：复用 `gh-proxy.com` / `hk.gh-proxy.com` 多镜像加速兜底并自动感知 `ProxyHub` 本地活跃代理端口，保证国内无代理环境也能顺畅检查与下载；
    - 触发时机：支持启动后延迟静默检查（默认每日最多一次，可在设置中开关与「跳过此版本」），并在控制中心顶栏与设置页提供手动 **「🔄 检查更新」** 按钮。
  - [x] **静默下载、SHA-256 校验与原子热覆盖**：
    - 下载更新包（或带 `--silent-upgrade "<目标目录>"` 参数的单文件安装器）至临时目录并强制校验 `SHA256SUMS.txt`（缺失或不一致立即中止）；
    - 释放外部热更新脚本（或调用安装器 `--silent-upgrade`）：通知当前守护进程优雅退出 → 等待进程文件锁释放 → 自动备份核心配置到 `backups\pre_upgrade_*` → 仅替换核心 `*.exe`（失败则自动从 `.bak` 回滚）→ 重新执行 `--register-menu` → 自动重启新版 `--daemon` 与 `--center --just-upgraded`，弹窗提示升级完成且配置已保留。
  - [x] **UI 交互**：新增 [`UpdateDialogForm`](src/AutoUpdateEngine.cs)（当前版本 → 最新版本、Release Notes、下载进度条、「🚀 立即无损升级」「跳过此版本」「稍后提醒」）。

---

## 七、2026-12-29 全量文档与代码审查遗留项汇总

### 1. 近期改动收尾（短平快）
- [x] **修复顶栏窄宽重叠**：[`MainCenterForm.cs`](src/MainCenterForm.cs) 新增 `LayoutTopBar()` 动态右对齐 `_btnAccountSync` / `_btnCheckUpdate` / `_btnStartDaemon` / `_btnSettings` 并自适应缩短 `_lblBucketBadge`，980px 窄宽零重叠。
- [x] **同步 [`README.md`](README.md)**：已同步顶栏「🔑 账号与同步」、设置页「账号与云同步」、多网盘 OAuth 绑定与 DPAPI 加密、多版本备份列表、`📥 导入 config.enc`、无损升级 / GitHub 自动更新，以及 `v1.1.0` 新增的大文件零压缩分包直传（IDM/内置多线程自动合并）与 `Ctrl+Y` / 外部变更屏障 / 冲突转存。
- [x] **开源隐私脱敏与默认密钥路径收敛**：已移除公开设计文档中的昵称、企业 WiFi 名称与主机名；[`ToolboxConfig.cs`](src/ToolboxConfig.cs) 非便携模式下新建密钥路径已收敛至 `%LOCALAPPDATA%\ContextToolbox\secrets.local.json`（保留旧版 `D:\altare-video-share\config.json` 只读兼容）。
- [x] **重新打包发版产物**：已产出 `v1.1.0` 全套二进制、`dist\ContextToolbox_amd64-Setup.exe`、`dist\右键工具箱.exe`、`ContextToolbox-v1.1.0-win64-bin.zip` 与 `dist\SHA256SUMS.txt`。

### 2. 撤销树设计文档剩余未落地项
对照 [`右键工具箱-撤销树设计清单.md`](右键工具箱-撤销树设计清单.md) 与 [`右键工具箱-撤销树-SQL与状态机.md`](右键工具箱-撤销树-SQL与状态机.md)：
- [x] **外部变更监听与自动插入 `barrier` 屏障节点**：[`TransferDaemon.cs`](src/TransferDaemon.cs) 已接入按活跃路径增量订阅的 `FileSystemWatcher`（500ms 防抖 + 自操作路径抑制 + Vault/临时文件过滤），外部修改已跟踪路径时调用 [`UndoTreeStore.InsertExternalBarrierIfImpacted`](src/UndoTreeStore.cs) 自动插入 `barrier` 节点阻断 `Ctrl+Z`/分支穿越。
- [x] **资源管理器原生 `Ctrl+Y` 重做接管**：[`ExplorerShortcutHook.cs`](src/ExplorerShortcutHook.cs) 已补齐 `Ctrl+Y` 钩子并接入 [`Program.cs`](src/Program.cs) `--redo` 与托盘菜单；同步修复 `UndoTreeStore.HasUndoableNodeCached()` 查询 `'head_op_id'` 错写为 `'current_op_id'` 的 Bug。
- [x] **冲突处理补齐「恢复到别的位置」选项**：新增 `ConflictResolutionMode.Relocate`、[`UndoConflictPrompt`](src/UiControls.cs) 四选弹窗与安全防覆盖转存命名逻辑（`MainCenterForm` 与 `--undo`/`--redo` 均已复用）。
- [x] 同步更新两份撤销树设计文档中的 `[x]` 完成勾选状态。

### 3. 设备直传与超大文件分包（持续规划 → 核心底座已落地）
详见 [`右键工具箱-设备直传设计清单.md`](右键工具箱-设备直传设计清单.md)（目前已完成本地/OneDrive/S3/Google Drive 分包切片直传与 IDM/多线程自动合并引擎，其余远期信令/打洞按需再补）：
- [x] OneDrive 同步文件夹体验层（§11 / §13）：[`LargeFileTransferEngine.cs`](src/LargeFileTransferEngine.cs) 与 [`TransferDaemon.cs`](src/TransferDaemon.cs) `InboxAutoMergeLoop` 支持写入本地 OneDrive 设备收件箱、防冲突命名（`_接收N`）与落盘自动校验合并气泡通知。
- [x] 超大文件零压缩流切片器 + `.tbmanifest.json` 清单协议（§14.3，兼作 Telegram 大包切片快捷工具）：[`LargeFileTransferForm.cs`](src/LargeFileTransferForm.cs) 支持按固定份数（默认 10 份）与按单卷上限（默认 600 MB + <35% 尾包自动并包）切片，已接入右键菜单（`--split-send` / `--receive`）与工具箱快捷入口。
- [x] 多通道大文件分包上传 + B 机接收自动合并（§14.2 / §14.4）：支持 OneDrive `createUploadSession`（获取 `@microsoft.graph.downloadUrl` 推入 `IDMan.exe` 批量队列）、S3 预签名（推入 `IDMan.exe`）、Google Drive `resumable`（4MB 对齐 + `308` 续传 + 内置 4~16 线程 HTTP `Range` 下载器含 `401` 刷新与 ProxyHub 代理）；`FileShare.None` 独占检测 + 逐卷/整文件 SHA-256 校验自动合并及可选自动清理临时分卷。
- [ ] 远期可选扩展（§3 / §4）：CF Worker WebSocket DO 在线信令、设备配对指纹与局域网/IPv6 直连竞速。

---

## 八、认证方式演进方案（2026-12-29 记录，先记录后改）

> 背景：现行 Google 认证链为「DNSHE 免费域名 → Cloudflare 托管自定义域名 → Google 认证 → Cloudflare Auth Broker 中转」，步骤繁琐且单点依赖免费域名。用户确认 DNSHE 目前安稳，但需谨防万一（过期/回收/规则变化会导致所有用户 OAuth 登录一起中断）。v1.1.0 已移除内置个人 Broker 地址，改为用户自填。

### 结论：直连扶正为默认，Broker 降级为可选
- [x] **默认直连模式（已落地）**：[`CloudAccountEngine.cs`](src/CloudAccountEngine.cs) 已实现桌面应用型 OAuth 客户端 + 纯 `TcpListener(127.0.0.1, 0)` 本地回环回调 + PKCE（免管理员、零防火墙弹窗），用户自带 Google Cloud / Azure / Dropbox Client ID（BYO），`client_secret` 与 `refresh_token` 均仅存本机 DPAPI，刷新直连官方令牌接口，零域名、零服务器、零中转。`drive.file` 为非敏感权限，无需 Google 审核；切勿升级到 `drive` 全盘受限权限。
- [x] **配置向导（已落地）**：[`CloudSyncControl.cs`](src/CloudSyncControl.cs) 新增 [`DirectOAuthLoginDialog`](src/CloudSyncControl.cs) 图文直连授权向导（按钮直达 GCP / Azure / Dropbox 申请页，附带 Google OAuth 同意屏幕点「发布应用」防 7 天过期提示），Broker 留空点击登录自动引导至免域名直连模式。
- [x] **零 OAuth 通道补齐**：设备直传与云端收件箱已完整打通 **WebDAV（坚果云 / Alist / Nextcloud）** 与 **S3 / OneDrive 本地同步文件夹**，无任何 Auth 中转链接即可跨机全自动静默收发。
- [ ] **Broker 可选模式（保留）**：给不想建 GCP 项目的用户，地址由用户自填自建服务；不再内置任何个人地址。OneDrive/Dropbox 支持公开客户端 PKCE 直连，百度网盘相对麻烦，可继续走 Broker 或自填密钥。
- [ ] **红线**：不得把个人 Client Secret 写进开源代码/公开仓库（Google 条款禁止，泄露会被刷配额甚至吊销）。

### DNSHE 免费域名防万一清单
- [ ] 记录域名到期日与续期规则，提前续期并开自动提醒；账号开两步验证，注册邮箱保持可用。
- [ ] 导出并备份 Cloudflare DNS 记录与 Worker/KV 配置（Broker 部署脚本、环境变量清单），确保换域名/换账号能一键重建。
- [ ] 预备备用域名方案：长期托管 Broker 则考虑购买自有域名（年费几十元级），免费域名只作过渡；切换时同步更新 Google Cloud 授权回调 URI 与客户端默认配置。
- [ ] 客户端保留直连模式作为兜底：Broker/域名故障时用户可切直连继续用，不被单点绑死。
- [ ] 发布前按脱敏清单检查：代码/文档/产物不得含个人 Broker 地址、Client Secret、个人域名（与 SnapLens 验收清单 Q 节同口径）。

---

## 九、2026-12-29 实用主义验收发现与收口清单（已全部完成并随 v1.1.1 / v1.1.2 发布）

> 验收口径：v1.1.1 / v1.1.2 已完成设置体验、入口收敛、工程卫生与发版门禁整改，并经实机多轮验收与 GitHub Actions Windows CI（`csc.exe` + `dotnet build`）验证通过。
> 当前源码编译基线：`csc.exe /warn:4 /warnaserror+` 与 `dotnet build -c Release /p:TreatWarningsAsErrors=true` 均为 **0 错误、0 警告、0 缺失 BOM**，自测 **6/6 通过**。

### 1. 设置窗口信息架构（P0 · 用户点名问题）
- [x] **设置太挤且不可伸缩**：[`SettingsForm.cs`](src/SettingsForm.cs) 已改为 `FormBorderStyle.Sizable` + `MinimumSize(740, 560)` + 默认 `780×620` + 6 个页签全部 `AutoScroll = true`；卡片加宽并补齐左右 `Anchor`，[`BuildCloudTab`](src/SettingsForm.cs) 拆分原本拥挤的 Region / 配额 / 默认保留行，[`BuildAccountSyncTab`](src/SettingsForm.cs) 使用可随内容伸缩的 `AutoSize + GrowAndShrink` 与 `AutoScroll` 消除裁切。
- [x] **缺少功能搜索**：[`SettingsForm.cs`](src/SettingsForm.cs) 顶部新增 **「🔍 搜索设置」** 即时检索框与下拉列表（覆盖 **43 项**常用设置与细粒度热键/S3/FFmpeg/WebDAV/OAuth 字段，支持上下键与回车直达目标页签、自动滚动至视口并闪烁高亮目标控件）；[`MainCenterForm.cs`](src/MainCenterForm.cs) 顶栏正中放置紧凑搜索框（~6 字宽度），回车携带关键词直达设置（唯一匹配直接跳转高亮）。
- [x] **页签语义重叠**：页签明确区分为 **「☁ 云分享 (S3)」**（用于右键文件上传与外链分享）与 **「🔑 配置同步与账号」**（用于跨机加密配置备份、多 WebDAV / OAuth 账号绑定与 `config.enc` 离线密钥包），并在 S3 页提供跳转提示。

### 2. 功能入口碎片化（P1）
- [x] **顶栏布局收敛与常用入口保留**：按用户验收意见，移除顶栏冗余徽标（「● 单托盘守护运行中」「Altare U3 · 桶名」），居中放置紧凑搜索框，右侧保留高频按钮 **`📦 设备直传`** | **`🔑 账号同步`** | **`🔄 检查更新`** | [`▶ 启动守护`（仅未运行时显示）] | **`⚙ 统一设置`**；总览页与工具页入口命名统一，并修复总览 4 卡片底部按钮裁切（`CreateOverviewCard` 补 `Size(480, 238)`）。
- [x] **config.enc 导入/导出移出底栏**：底栏不再常驻 `导入/导出 config.enc`，统一收口进「🔑 配置同步与账号」底部独立卡片。

### 3. 交互与逻辑风险（P1）
- [x] **保存解耦容错**：[`SettingsForm.cs`](src/SettingsForm.cs) `OnSaveClick` 已拆分为核心设置保存、云同步输入保存、右键注册表刷新、托盘守护热重载 4 个独立异常隔离步骤，联动项出错仅提示警告，不再连坐丢失核心模块/S3 设置。
- [x] **测试按钮语义按页签联动且去重**：[`SettingsForm.cs`](src/SettingsForm.cs) 底栏测试按钮最终收敛为仅在「☁ 云分享 (S3)」显示 **「🔗 测试 S3 连接」**；「🔑 配置同步与账号」页仅保留渠道右侧内联 **「🔗 测试」**（已在 `v1.1.2` 移除底栏重复的「🔗 测试当前渠道」）。
- [x] **右键菜单膨胀**：[`UiControls.cs`](src/UiControls.cs) 已升级为二级分层级联菜单——高频单点操作（极速复制/移动、一键解锁、复制路径、撤销、打开控制中心）留在第一层，其余按功能归入「📦 发送与云端分享 ▶」「🔓 更多解锁操作 ▶」「🛠 更多快捷工具 ▶」「🗂 目录整理与打包工具 ▶」「📥 传输队列与收件箱 ▶」子菜单（文件菜单 14→8 项、文件夹 13→7 项、空白处 11→5 项），同时去掉硬编码 `Altare` 字样。
- [x] **设备直传三页说明补齐**：[`LargeFileTransferForm.cs`](src/LargeFileTransferForm.cs) 三页签已补充通道差异说明、默认收件箱落盘路径（`_devCfg.InboxDir`）以及第 3 页「纯本地离线切片、不自动上传」明确提示。

### 4. 工程卫生、安全与发版门禁（P0/P2）
- [x] **P0 · 修复 6 个文件丢失 UTF-8 BOM + 新增 `.editorconfig` 防复发**：已通过 `fix-bom.ps1` 全量规范化为 UTF-8 with BOM + CRLF，并新增 [`.editorconfig`](.editorconfig) 约束编辑器保存 `.cs`/`.ps1` 强制 `utf-8-bom + crlf`；`fix-bom.ps1` 排除 `bin/obj/dist/backups`，全仓缺失 BOM 数为 **0**。
- [x] **P0 · 修复 DPAPI fail-open 漏洞**：[`CloudAccountEngine.cs`](src/CloudAccountEngine.cs) `DpapiHelper.Protect` 加密失败时记录 `DiagnosticLog.Error` 并直接抛出 `CryptographicException` 中止保存，杜绝明文落盘。
- [x] **P0 · 打包前自测门禁 + GitHub Actions 双构建 CI**：[`Build-Setup.ps1`](Build-Setup.ps1) 主程序编译启用 `/warn:4 /warnaserror+` 并在打包前强制运行 [`tests/Run-SelfTests.ps1`](tests/Run-SelfTests.ps1)；统一 `csc.exe`、自测脚本与 [`ContextToolbox.csproj`](ContextToolbox.csproj) 的 8 项程序集引用；新增 [`.github/workflows/ci.yml`](.github/workflows/ci.yml) 在 `windows-latest` 上校验双构建；[`.gitignore`](.gitignore) 补充 `bin/`、`obj/`、`bak_*/`，不再往根目录写重复 `ContextToolbox_amd64-Setup.exe`。
- [x] **P2 · 清零 7 个 `CS0649` 编译警告**：[`LocalHotkeyBridge.cs`](src/LocalHotkeyBridge.cs) 补齐 `FastCopyProgressSnap` 默认初始值，[`ToolboxConfig.cs`](src/ToolboxConfig.cs) 初始化 `UploadResultItem.Error`，[`LargeFileTransferEngine.cs`](src/LargeFileTransferEngine.cs) 移除未使用的 `CloudInboxItem.RemoteManifestPath`，`/warn:4 /warnaserror+` 零警告通过。
- [x] **P2 · 关键路径静默失败收敛**：在 [`ToolboxConfig.cs`](src/ToolboxConfig.cs) 新增线程安全诊断日志 `DiagnosticLog`（写入 `logs\diag_yyyyMMdd.log`），并为 `DpapiHelper.Protect/Unprotect`、`CloudAccountStore.Load`（同时接入 `.bak` 回退）、`OAuth.UserInfo`、`AutoUpdateEngine` 升级前备份、`DeviceTransferConfig` 写盘、`CloudDeviceInbox` 接收后云端清理、IDM 刷新直链、4 通道清单解析/删除，以及 `TransferDaemon` 的 `InboxAutoMergeLoop` / `CloudInboxSyncLoop` 异常路径全部补齐日志记录。
- [x] **P2 · 文档与验收矩阵同步**：已更新 [设备直传清单 §14.5 / §14.6](右键工具箱-设备直传设计清单.md) 并新增 [`CHANGELOG.md`](CHANGELOG.md) 汇总全版本更新记录。
- [x] **P2 · IDE 导航 `.csproj` + 轻量 `csc.exe` 自测套件**：已新增 [`ContextToolbox.csproj`](ContextToolbox.csproj) 与 [`tests/Run-SelfTests.ps1`](tests/Run-SelfTests.ps1)（含 [`tests/SelfTestRunner.cs`](tests/SelfTestRunner.cs)），一键执行 BOM/CRLF 校验 + 全源码 `/warn:4 /warnaserror+` 编译 + **6 项**核心模块单测。
- [ ] **P2 · 远期代码结构拆分**：后续版本按需拆分 2000+ 行单文件（`UndoTreeStore.cs`、`LargeFileTransferEngine.cs`、`TransferDaemon.cs`、`MainCenterForm.cs`）及合并 `Build-Setup.ps1` / `Install-Toolbox.ps1` 公共编译逻辑。

### 5. 验收结论与发版记录
- **复验 & 发版状态**：`v1.1.1`（`825ef27` / `033716a`，CI `52511140249` `success`）已完成验收；随后 `v1.1.2`（`368acb1`，CI `52557364614` `success`）修复第十节全部实机复测问题并正式发布，旧版 `v1.1.0` / `v1.1.1` 已清理删除。详见 [`CHANGELOG.md`](CHANGELOG.md)。

---

## 十、2026-12-29 实机复测新发现问题记录（已全部修复落地）

- [x] **P1 · 接收端切换代理/瞬断网后任务被永久跳过，网络恢复也无法自动重下**
  - [`TransferDaemon.cs`](src/TransferDaemon.cs) `CloudInboxSyncLoop` 改为 30s → 90s → 5 分钟冷却并重置计数，切节点/网络恢复后自动重拉，不再永久拉黑；
  - [`LargeFileTransferEngine.cs`](src/LargeFileTransferEngine.cs) `RangeDownloader` 补齐单段与单流瞬断重连、自动重探活跃代理及 `Range` 断点续传；
  - [`LargeFileTransferForm.cs`](src/LargeFileTransferForm.cs) 同步放宽收件箱两处微裁切文案（`收完自动清理云端副本（省空间）` 与 `收件箱目录:`）。
- [x] **P0 · 按 F10 唤起控制中心延迟明显，且延迟期间连按 F10 会弹出多个控制中心窗口**
  - [`Program.cs`](src/Program.cs) `--center` 入口新增 `Local\ContextToolbox_MainCenter_SingleInstance` 单实例 `Mutex`（重复拉起时直接前置唤醒已有窗口并退出）；
  - [`TransferDaemon.cs`](src/TransferDaemon.cs) `ToggleControlCenter()` 增加 320ms 防抖与 3.5s 启动空窗期保护，彻底杜绝连按多开；
  - [`MainCenterForm.cs`](src/MainCenterForm.cs) 将重控件 `ProxyHubControl` 改为按需懒加载，显著加快控制中心冷启动速度。
- [x] **P1 · 云端收件箱每 2.5 秒自动刷新打断选中状态，导致无法点「🗑 删除云端副本」**
  - [`LargeFileTransferForm.cs`](src/LargeFileTransferForm.cs) `RenderInboxList()` 升级为数据签名防重绘（无变化不刷新）+ 重绘前后按 `TransferId` 保留选中行与滚动位置；
  - 新增 `DeviceInboxStatusFile.RemoveRecord(...)`，选中已清理云端副本的纯本地历史记录时可直接确认移除，不再无响应。
- [x] **P1 · 代理化启动器去硬编码重构（移除 Antigravity / OpenCode 大按钮，改为通用「代理程序清单」管理面板）**
  - [`ProxyHubControl.cs`](src/ProxyHubControl.cs) 取消两个硬编码大按钮，单行收敛为 **「📂 选择 EXE 走代理」** + **「📋 代理程序清单…」** + SubProbe/右键管理/重新探测（彻底消除第二行裁切）；
  - 新增 [`ProxyAppsManagerForm`](src/ProxyHubControl.cs) 管理小面板，展示所有走代理程序（名称/路径/模式与参数/状态），支持**双击直接复制路径**、一键代理启动、增删改、一键扫描本机常见工具，并持久化进 `proxy_hub.json` 随云同步跨机带走。
- [x] **P0 · 修复 OneDrive API `/content` 302 跨源重定向失效（导致 AB 机设备列表为空 & 无法拉取清单）**
  - [`CloudAccountEngine.cs`](src/CloudAccountEngine.cs) `HttpSend` 修复 `.NET Framework 4.x` 下 `AllowAutoRedirect = false` 收到 `302 Found` 走 `try` 正常返回而非 `WebException` 的底层缺陷，跟跳 `Location` 并在跨源时剥离 `Authorization` 头；
  - [`tests/SelfTestRunner.cs`](tests/SelfTestRunner.cs) 新增本地回环 `TcpListener` 302 跨源跳转 + 认证头剥离自动化单测（自测扩展至 6/6）。
- [x] **P1 · 按网盘渠道独立存储 Auth 中转 + `👁 显示/隐藏` 开关 + 中转登录修复 + 消除重复测试按钮**
  - [`CloudAccountEngine.cs`](src/CloudAccountEngine.cs) 新增按渠道独立的 `ProviderBrokers`，不再跨网盘串用同一条中转链接；
  - [`CloudSyncControl.cs`](src/CloudSyncControl.cs) 新增 Auth 中转右侧 `👁 显示 / 🙈 隐藏` 按钮、账号状态显式带渠道名、修复空 Broker 点「🔑 中转登录」误跳直连弹窗并补齐「🗑 清空已存凭据」按钮；
  - [`SettingsForm.cs`](src/SettingsForm.cs) 移除第 6 页底栏重复的「🔗 测试当前渠道」按钮，统一保留渠道右侧内联「🔗 测试」；
  - [`LargeFileTransferEngine.cs`](src/LargeFileTransferEngine.cs) & [`LargeFileTransferForm.cs`](src/LargeFileTransferForm.cs) 将 Google Drive 上传升级为 16 MB 流式分块 + 最多 3 线程多卷并发上传。

---

## 十一、v1.2.0 规划：面向他人的口令传输（无需同账号登录）

> 背景：`v1.1.x` 已打通「本人多台电脑同账号零干预静默直传」。下一步扩展「发给陌生人/朋友」场景，参考远程软件输入验证码/口令即可互传，同时坚持零中心化运维负担。

- [ ] **方案 A（实时 P2P 口令直传 · 集成 `croc` 引擎至资源下载中心）**
  - 在资源下载中心新增可选组件 `croc.exe`（MIT 开源单文件 Go 引擎，~8 MB，按需下载）；
  - 发送端选文件自动生成一次性口令（如 `7341-star-moon`），接收端在工具箱输入口令即可端到端加密直传（局域网满速千兆、公网自动打洞/公共中继兜底，免登录网盘、不占云空间、支持断点续传）。
- [ ] **方案 B（离线 6 位异步取件码 · 复用自有 S3 / Worker）**
  - 发送端上传分包至自有 S3 桶并写入带过期时间的 `_pickup/<6位码>.json` 清单索引（可叠加口令加密）；
  - 接收端免登录任意账号，在收件箱输入 6 位取件码即可异步多线程/IDM 拉取并校验 SHA-256 合并，适合发送方离线后对方隔天领取。

---

## 十二、2026-12-30 复查结论与 v1.2.0 范围收窄记录

> 复查对象：`v1.1.2` 代码实况与文档声明一致性。结论：**第九节 Batch 1 / Batch 2 与第十节实机问题已全部达标并随 v1.1.1 / v1.1.2 发布**，本地代码已提交入库，远端仅保留 `v1.1.2` tag；本节补记复查结论，文档文件（`README.md`、`CHANGELOG.md`、本文件、设备直传清单）同步修改待提交推送。

### 1. 复查通过项（v1.1.2）

- [x] **源码提交与版本收敛**：`825ef27`（v1.1.1 feat）→ `033716a`（发版门禁 chore）→ `368acb1`（v1.1.2 fix）三提交均已落库；程序集版本与 `AppVersionInfo.Version` 均为 `1.1.2`；远端 tag 仅保留 `v1.1.2`，旧版 `v1.1.0` / `v1.1.1` 已清理；仓库根目录不再保留重复 `ContextToolbox_amd64-Setup.exe`。
- [x] **发布门禁与双构建**：`tests/Run-SelfTests.ps1` 完整实跑通过（编码卫生 → `/warn:4 /warnaserror+` 编译 → 单测 **6/6**）；`dotnet build ContextToolbox.csproj -c Release` 0 警告 0 错误，与 `csc.exe` 路径一致；`Build-Setup.ps1` 已在打包前强制跑自测，`.github/workflows/ci.yml` 双构建校验在册。
- [x] **DPAPI fail-closed**：`DpapiHelper.Protect` 加密失败记录 `DiagnosticLog.Error` 后抛 `CryptographicException` 中止保存，明文回退已删除。
- [x] **OneDrive 302 跨源重定向**、**F10 单实例防多开 + 懒加载**、**按渠道独立 Auth 中转 `ProviderBrokers`**、**搜索 43 项索引**、**断网冷却重试（30s→90s→5 分钟重置）**、**收件箱防重绘 + `RemoveRecord`**、**通用代理程序清单**：均已在代码中实测定位真实，与 `CHANGELOG.md` §v1.1.2 记录一致。

### 2. 仍可优化（非阻断，排期在 v1.2.0 之后）

- [ ] **静默失败面继续收敛**：全仓空 `catch {}` 仍约 277 处，集中在守护/直传主路径；关键用户可见结果已补日志，剩余项建议只按白名单补齐（云端清理、IDM 推送失败等），不追求全仓归零。
- [ ] **远期拆分**：`UndoTreeStore.cs`、`LargeFileTransferEngine.cs`、`TransferDaemon.cs`、`MainCenterForm.cs` 等 2000+ 行单文件切分，及 `Build-Setup.ps1` / `Install-Toolbox.ps1` 公共逻辑合并。

---

## 十三、v1.2.0 规划：收窄为「非同一账号登录分享文件测试」+ 上传/下载暂停与快速取消评估

> **范围收窄（2026-12-30 确认）**：`v1.2.0` 唯一改动主题是**非同一账号登录的文件分享测试**，第十一节原「方案 A（croc 实时直传）/ 方案 B（S3 6 位取件码）」降为该测试的备选实现路径，先验证可行性与体验，再决定是否扶正为正式功能；期间不新增其它功能面。上传/下载的**暂停**与**快速取消**作为本轮测试的验收评估项一并核查（现状见下），结论决定是否纳入本版或顺延。

### 1. 唯一主题：非同一账号登录分享文件测试

- [ ] **场景定义**：发送方上传文件后，接收方在**未登录发送方同一云账号**的前提下接收（对比 `v1.1.x` 同账号静默互见）。候选路径沿用第十一节：方案 A（croc 口令实时 P2P）、方案 B（自有 S3 `_pickup/<取件码>.json` 异步领取），先各做一次小规模实测再选型。
- [ ] **测试维度**：免登录接收体验、链接/口令有效期与失效提示、中文文件名与大文件（>100 MB）、接收方无需装 IDM 时的内置下载、失败重试与错误文案、分享方离线后领取（方案 B）。

### 2. 上传 / 下载暂停与快速取消：现状盘点（2026-12-30 代码实查）

- **快速取消（基本绿）**：设备直传窗口与各引擎均已贯通 `CancellationToken`——[`LargeFileTransferForm.cs`](src/LargeFileTransferForm.cs) 每项操作一份 `_cts`、关闭窗口即 `CancelRunning()`，多线程下载器在分段与单流读循环中检查令牌（[`LargeFileTransferEngine.cs`](src/LargeFileTransferEngine.cs) `MultiThreadHttpDownloader`），S3 上传亦收令牌。短板：阻塞中的 `HttpWebRequest` 读写要等当前读/写返回（缓冲 64 KB、超时最长 60s）才响应取消，体感「点了取消还要等一下」。
- **暂停（覆盖不均）**：云端队列上传已有完整暂停闸门——[`UploadForm.cs`](src/UploadForm.cs) 的 `_pauseGate` 与守护进程 `_cloudPauseGate`，[`S3Client.cs`](src/S3Client.cs) `UploadFile` 接受 `pauseGate`；但设备直传上传调用处传 `null` 闸门，内置多线程下载器**无暂停参数**，只能取消、不能暂停续传。另注意：暂停若无落盘状态等于白暂停——S3 分片需保存 `UploadId` 与已完成分片清单、下载需保留 `.tbpart` 与已下载字节偏移，才谈得上「暂停后继续」。

### 3. 本轮评估清单（先评估，后决定纳入与否）

- [x] **快速取消优先于暂停（已落地并完成自查加固）**：[`LargeFileTransferEngine.cs`](src/LargeFileTransferEngine.cs) 新增 `TransferControls.Track()`——令牌取消即 `HttpWebRequest.Abort()`，阻塞的 `GetResponse/Read/Write` 立即中断；重试退避改 `SleepCancellable` 分片检查，已覆盖 WebDAV（含 `GetResponse`）、OneDrive（256 KB 流式分块）、GDrive、S3 与多线程下载器；手动中止安静重置状态栏不弹红色报错窗。
- [x] **暂停范围收窄（已落地）**：`pauseGate` 贯通 `MultiThreadHttpDownloader`（探测/单流/分段）、`CloudChunkTransferEngine.UploadPartStreamingEx`（本地/S3/WebDAV/OneDrive/GDrive）、`DownloadAndMergeItem`；设备直传窗口发送/接收页新增「⏸ 暂停 / ▶ 继续」按钮（单闸门、状态栏暂停提示、开始复位、结束/取消复位），收件箱底栏宽度已收敛避免 `MinimumSize(760, 580)` 重叠。分卷已下载字节保留在 `_parts_*`、`.tbpart` 可被下次接收跳过/续传。
- [x] **GitHub Release 自动更新 `HTTP 302` 修复（已落地）**：[`AutoUpdateEngine.cs`](src/AutoUpdateEngine.cs) 修复 `.NET Framework 4.x` 下 `AllowAutoRedirect=false` 收到 `302` 走 `try` 分支写出 0 字节文件的问题，并强化 `DownloadSmallWithMirrors` 拒空正文与 `ParseExpectedSha256` BOM 兼容。
- [x] **统一验收用例（已落地）**：[`tests/SelfTestRunner.cs`](tests/SelfTestRunner.cs) 扩展至 **8 项**（第 7 项分享文本往返/暂停取消，第 8 项 `AutoUpdateEngine` 本地回环 `302 -> 200` 下载跟随 + `SHA256SUMS` 解析）；`Run-SelfTests.ps1` **8/8 通过**（含 BOM/CRLF 与 `/warnaserror+`）。
- [x] **非同账号分享最小链路（已落地并补齐 OneDrive 免登录回退）**：未引入 croc 二进制与 S3 6 位取件码索引；改为复用现有预签名直链 + `CTB-SHARE1:` 分享文本（清单 JSON Base64），发送页「复制分享文本发给朋友」、接收页剪贴板导入自动识别；OneDrive 未登录时直接回退清单预签名直链且外部分享导入清空远端删除 ID 保护发送方云端副本。后续实测若需取件码/口令体验再评估方案 A/B。
