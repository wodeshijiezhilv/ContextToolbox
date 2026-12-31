// TransferDaemon.cs
// 统一单托盘守护进程 + 双泳道任务队列引擎（LocalLane 本地磁盘泳道 + CloudLane 云端上传泳道）
// 特性：
//   - 一个系统托盘图标统一接管：FastCopy 全局热键 (Alt+C/X/V) + 本地极速队列 + Altare 云端压缩上传队列
//   - 双泳道独立线程并发执行：慢速云端上传绝不阻塞高速本地复制
//   - 持久化 transfer_queue.json，支持分泳道暂停/继续、单条取消、失败重试、重启恢复
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ContextToolbox
{
    [DataContract]
    internal class DaemonCommand
    {
        [DataMember(Name = "action")] public string Action { get; set; }
        // action: enqueue_local | enqueue_cloud | pause_lane | resume_lane | cancel | retry | remove | clear_done | reload_config | quit
        [DataMember(Name = "lane", EmitDefaultValue = false)] public string Lane { get; set; } // "local" | "cloud" | "all"
        [DataMember(Name = "kind", EmitDefaultValue = false)] public string Kind { get; set; } // "copy" | "move" | "upload"
        [DataMember(Name = "files", EmitDefaultValue = false)] public List<string> Files { get; set; }
        [DataMember(Name = "dest_dir", EmitDefaultValue = false)] public string DestDir { get; set; }
        [DataMember(Name = "days", EmitDefaultValue = false)] public int Days { get; set; }
        [DataMember(Name = "compress", EmitDefaultValue = false)] public bool Compress { get; set; }
        [DataMember(Name = "preset", EmitDefaultValue = false)] public string Preset { get; set; }
        [DataMember(Name = "task_id", EmitDefaultValue = false)] public string TaskId { get; set; }

        // --- Undo Tree 扩展字段
        [DataMember(Name = "op_uuid", EmitDefaultValue = false)] public string OpUuid { get; set; }
        [DataMember(Name = "plan_path", EmitDefaultValue = false)] public string PlanPath { get; set; }
        [DataMember(Name = "out_path", EmitDefaultValue = false)] public string OutPath { get; set; }
        [DataMember(Name = "op_id", EmitDefaultValue = false)] public long OpId { get; set; }
        [DataMember(Name = "pid", EmitDefaultValue = false)] public int Pid { get; set; }
        [DataMember(Name = "started_at", EmitDefaultValue = false)] public long StartedAt { get; set; }
        [DataMember(Name = "mode", EmitDefaultValue = false)] public string Mode { get; set; } // "abort" | "skip" | "force" | "relocate"
        [DataMember(Name = "relocate_dir", EmitDefaultValue = false)] public string RelocateDir { get; set; }
        [DataMember(Name = "source_tag", EmitDefaultValue = false)] public string SourceTag { get; set; }
        [DataMember(Name = "include_over_cap", EmitDefaultValue = false)] public bool IncludeOverCap { get; set; }
        [DataMember(Name = "expect_json", EmitDefaultValue = false)] public bool ExpectJson { get; set; }
        [DataMember(Name = "batch_title", EmitDefaultValue = false)] public string BatchTitle { get; set; }
        [DataMember(Name = "batch_items", EmitDefaultValue = false)] public List<BatchActionDto> BatchItems { get; set; }
    }

    [DataContract]
    internal class DaemonResponse
    {
        [DataMember(Name = "ok")] public bool Ok { get; set; }
        [DataMember(Name = "available")] public bool Available { get; set; }
        [DataMember(Name = "op_id")] public long OpId { get; set; }
        [DataMember(Name = "op_uuid", EmitDefaultValue = false)] public string OpUuid { get; set; }
        [DataMember(Name = "plan_path", EmitDefaultValue = false)] public string PlanPath { get; set; }
        [DataMember(Name = "out_path", EmitDefaultValue = false)] public string OutPath { get; set; }
        [DataMember(Name = "state", EmitDefaultValue = false)] public string State { get; set; }
        [DataMember(Name = "message", EmitDefaultValue = false)] public string Message { get; set; }
        [DataMember(Name = "has_conflict")] public bool HasConflict { get; set; }
        [DataMember(Name = "conflict_detail", EmitDefaultValue = false)] public string ConflictDetail { get; set; }
        [DataMember(Name = "done_count")] public int DoneCount { get; set; }
        [DataMember(Name = "skipped_count")] public int SkippedCount { get; set; }
        [DataMember(Name = "failed_count")] public int FailedCount { get; set; }
        [DataMember(Name = "vault_files")] public int VaultFiles { get; set; }
        [DataMember(Name = "vault_bytes")] public long VaultBytes { get; set; }
        [DataMember(Name = "eligible_files")] public int EligibleFiles { get; set; }
        [DataMember(Name = "eligible_bytes")] public long EligibleBytes { get; set; }
    }

    internal static class DaemonClient
    {
        public const string PipeName = "ContextToolbox_DaemonPipe_v1";
        public const string MutexName = "Local\\ContextToolbox_Daemon_SingleInstance_v1";

        public static bool IsDaemonRunning()
        {
            try
            {
                using (Mutex.OpenExisting(MutexName)) return true;
            }
            catch { return false; }
        }

        public static bool EnsureDaemonStarted()
        {
            if (IsDaemonRunning()) return true;
            try
            {
                Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--daemon")
                {
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                for (int i = 0; i < 35; i++)
                {
                    Thread.Sleep(100);
                    if (IsDaemonRunning()) return true;
                }
            }
            catch { }
            return IsDaemonRunning();
        }

        public static bool SendCommand(DaemonCommand cmd, bool autoStart)
        {
            if (cmd == null) return false;
            if (autoStart) EnsureDaemonStarted();

            byte[] payload;
            var ser = new DataContractJsonSerializer(typeof(DaemonCommand));
            using (var ms = new MemoryStream())
            {
                ser.WriteObject(ms, cmd);
                payload = ms.ToArray();
            }

            for (int attempt = 0; attempt < (autoStart ? 8 : 2); attempt++)
            {
                try
                {
                    using (var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                    {
                        client.Connect(600);
                        byte[] lenBytes = BitConverter.GetBytes(payload.Length);
                        client.Write(lenBytes, 0, 4);
                        client.Write(payload, 0, payload.Length);
                        client.Flush();
                        byte[] ack = new byte[2];
                        client.Read(ack, 0, 2);
                        return true;
                    }
                }
                catch { Thread.Sleep(160); }
            }
            return false;
        }

        public static DaemonResponse SendRequest(DaemonCommand cmd, bool autoStart)
        {
            if (cmd == null) return new DaemonResponse { Ok = false, Message = "空命令" };
            cmd.ExpectJson = true;
            if (autoStart) EnsureDaemonStarted();

            byte[] payload;
            var ser = new DataContractJsonSerializer(typeof(DaemonCommand));
            using (var ms = new MemoryStream())
            {
                ser.WriteObject(ms, cmd);
                payload = ms.ToArray();
            }

            for (int attempt = 0; attempt < (autoStart ? 10 : 2); attempt++)
            {
                try
                {
                    using (var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                    {
                        client.Connect(800);
                        byte[] lenBytes = BitConverter.GetBytes(payload.Length);
                        client.Write(lenBytes, 0, 4);
                        client.Write(payload, 0, payload.Length);
                        client.Flush();

                        byte[] respLenBuf = new byte[4];
                        if (ReadExactClient(client, respLenBuf, 4))
                        {
                            int rLen = BitConverter.ToInt32(respLenBuf, 0);
                            if (rLen > 0 && rLen < 4 * 1024 * 1024)
                            {
                                byte[] rData = new byte[rLen];
                                if (ReadExactClient(client, rData, rLen))
                                {
                                    var rSer = new DataContractJsonSerializer(typeof(DaemonResponse));
                                    using (var rms = new MemoryStream(rData))
                                        return (DaemonResponse)rSer.ReadObject(rms);
                                }
                            }
                        }
                        return new DaemonResponse { Ok = false, Message = "守护进程返回无效响应" };
                    }
                }
                catch { Thread.Sleep(160); }
            }
            return new DaemonResponse { Ok = false, Message = "无法连接后台守护进程" };
        }

        static bool ReadExactClient(Stream s, byte[] buf, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = s.Read(buf, got, count - got);
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }
    }

    internal class TransferDaemonContext : ApplicationContext
    {
        readonly NotifyIcon _tray;
        readonly Control _invoker;
        readonly ContextMenuStrip _menu;
        readonly ToolStripMenuItem _miStatus;
        readonly ToolStripMenuItem _miQueue;
        readonly ToolStripMenuItem _miPauseLocal;
        readonly ToolStripMenuItem _miPauseCloud;
        readonly ToolStripMenuItem _miClipGuard;

        readonly LocalGlobalHotkeys _hotkeys;
        readonly ExplorerShortcutHook _explorerHook;
        Process _clipGuardProc;
        List<string> _virtualClipPaths = new List<string>();
        bool _virtualClipIsCut;

        readonly object _lock = new object();
        readonly object _logLock = new object();
        readonly UndoTreeStore _undoTree;
        readonly object _watchLock = new object();
        readonly Dictionary<string, FileSystemWatcher> _fsWatchers = new Dictionary<string, FileSystemWatcher>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> _pendingFsEvents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        System.Threading.Timer _fsDebounceTimer;
        TransferQueueFile _queue;
        AppConfig _cfg;

        readonly AutoResetEvent _wakeLocal = new AutoResetEvent(false);
        readonly AutoResetEvent _wakeCloud = new AutoResetEvent(false);
        readonly ManualResetEventSlim _cloudPauseGate = new ManualResetEventSlim(true);
        readonly CancellationTokenSource _shutdownCts = new CancellationTokenSource();

        CancellationTokenSource _cloudActiveCts;
        string _cloudActiveTaskId;
        Stopwatch _cloudUploadSw;
        string _localActiveTaskId;
        Process _localEngineProc;
        volatile bool _localCancelRequested;
        volatile bool _clipGuardWanted;
        long _clipGuardGen;
        int _cgRapidCrashCount;
        DateTime _cgLastStartUtc = DateTime.MinValue;
        readonly object _cgLock = new object();

        string _lastCompletedUrl;
        string _lastCompletedName;
        string _lastReceivedFilePath;
        long _lastSaveTick;
        string _lastTrayTip;
        string _lastStatusMenuText;
        string _lastQueueMenuText;

        public TransferDaemonContext()
        {
            Directory.CreateDirectory(AppPaths.LogDir);
            _cfg = AppConfig.LoadUnified();
            _undoTree = new UndoTreeStore(WriteLog);
            _undoTree.Initialize();
            if (_undoTree.Available)
            {
                _undoTree.RunCrashRecoveryOnStartup();
                _undoTree.IngestInboxManifests();
            }

            _queue = TransferQueueStore.Load();
            bool recovered = false;
            foreach (var it in _queue.Items)
            {
                if (it.Status == "running" || it.Status == "compressing" || it.Status == "uploading")
                {
                    it.Status = "pending";
                    it.Progress = 0;
                    it.SpeedText = "";
                    it.EtaText = "";
                    it.DetailText = "上次中断，已重新排队";
                    recovered = true;
                }
            }
            if (recovered) TransferQueueStore.Save(_queue);
            if (_queue.CloudPaused) _cloudPauseGate.Reset(); else _cloudPauseGate.Set();

            _invoker = new Control();
            var h = _invoker.Handle;

            // 7 组可自定义全局热键（复制/剪切/粘贴/撤销/一键解锁/解锁粉碎/一键呼出控制中心 F10）
            _hotkeys = new LocalGlobalHotkeys();
            _hotkeys.OnCopy += () => CaptureExplorerSelection(false);
            _hotkeys.OnCut += () => CaptureExplorerSelection(true);
            _hotkeys.OnPaste += ExecuteExplorerPaste;
            _hotkeys.OnUndo += ExecuteExplorerUndo;
            _hotkeys.OnUnlock += ExecuteExplorerQuickUnlock;
            _hotkeys.OnShred += ExecuteExplorerQuickShred;
            _hotkeys.OnOpenCenter += ToggleControlCenter;
            _hotkeys.OnMusicRec += () => LaunchSelf("--music-rec-live");
            _hotkeys.Apply(_cfg.Settings);

            // 统一托盘菜单（完整保留 Fastcopy 监控、断环与日志系统）
            _menu = new ContextMenuStrip();
            _miStatus = new ToolStripMenuItem("状态：双泳道空闲") { Enabled = false };
            _miQueue = new ToolStripMenuItem("📥 查看双泳道传输队列", null, (s, e) => LaunchSelf("--queue"));
            var miCenter = new ToolStripMenuItem("🧰 打开工具箱控制中心", null, (s, e) => LaunchSelf("--center"));
            var miDevSend = new ToolStripMenuItem("📦 设备直传（发送到我的设备）", null, (s, e) => LaunchSelf("--split-send"));
            var miDevInbox = new ToolStripMenuItem("📥 云端收件箱（自动接收）", null, (s, e) => LaunchSelf("--receive"));
            var miCloud = new ToolStripMenuItem("☁ 云端对象存储管理", null, (s, e) => LaunchSelf("--cloud"));
            var miUnlock = new ToolStripMenuItem("🔓 文件占用解锁面板…", null, (s, e) => LaunchSelf("--unlock"));
            var miMusicRec = new ToolStripMenuItem("🎵 听歌识曲（声卡/麦克风）", null, (s, e) => LaunchSelf("--music-rec-live"));
            var miUndo = new ToolStripMenuItem("↩ 撤销当前树节点 (Alt+Z / Ctrl+Z)", null, (s, e) => LaunchSelf("--undo"));
            var miRedo = new ToolStripMenuItem("↪ 重做下一节点 (Ctrl+Y)", null, (s, e) => LaunchSelf("--redo"));
            var miUndoTree = new ToolStripMenuItem("🌳 撤销树时间线与历史面板", null, (s, e) => LaunchSelf("--history"));

            _miPauseLocal = new ToolStripMenuItem("⏸ 暂停本地磁盘泳道", null, (s, e) => ToggleLanePause("local"));
            _miPauseCloud = new ToolStripMenuItem("⏸ 暂停云端上传泳道", null, (s, e) => ToggleLanePause("cloud"));

            _miClipGuard = new ToolStripMenuItem("🛡 剪贴板异常监控 + UU自动断环", null, (s, e) => ToggleClipGuardFromMenu())
            {
                Checked = _cfg.Settings.EnableClipGuard,
                CheckOnClick = true
            };

            var miLogs = new ToolStripMenuItem("📋 查看日志与取证…");
            miLogs.DropDownItems.Add("打开剪贴板与 UU 断环日志 (clipguard.log)", null, (s, e) => OpenLogFile(AppPaths.ClipGuardLogPath));
            miLogs.DropDownItems.Add("打开工具箱守护日志 (daemon.log)", null, (s, e) => OpenLogFile(GetDaemonLogPath()));
            miLogs.DropDownItems.Add("打开本地复制引擎日志 (engine.log)", null, (s, e) => OpenLogFile(AppPaths.FastCopyEngineLogPath));
            miLogs.DropDownItems.Add(new ToolStripSeparator());
            miLogs.DropDownItems.Add("执行一次剪贴板取证快照 (ClipProbe)", null, (s, e) => RunClipProbeOnce());
            miLogs.DropDownItems.Add("打开全部日志文件夹", null, (s, e) => OpenFolderSafe(AppPaths.LogDir));

            var miTopMenu = new ToolStripMenuItem("📌 自定义外置右键…", null, (s, e) => LaunchSelf("--settings-topmenu"));
            var miHotkeys = new ToolStripMenuItem("⌨ 自定义快捷键设置…", null, (s, e) => LaunchSelf("--settings-hotkeys"));
            var miSettings = new ToolStripMenuItem("⚙ 工具箱统一设置", null, (s, e) => LaunchSelf("--settings"));
            var miExit = new ToolStripMenuItem("退出工具箱托盘守护", null, (s, e) => ExitDaemon());

            _menu.Items.AddRange(new ToolStripItem[]
            {
                _miStatus,
                new ToolStripSeparator(),
                miCenter,
                miDevSend,
                miDevInbox,
                _miQueue,
                miCloud,
                miUnlock,
                miMusicRec,
                miUndo,
                miRedo,
                miUndoTree,
                new ToolStripSeparator(),
                _miPauseLocal,
                _miPauseCloud,
                new ToolStripSeparator(),
                _miClipGuard,
                miLogs,
                miTopMenu,
                miHotkeys,
                miSettings,
                new ToolStripSeparator(),
                miExit
            });

            Icon appIcon = SystemIcons.Application;
            try
            {
                var ex = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (ex != null) appIcon = ex;
            }
            catch { }

            _tray = new NotifyIcon
            {
                Icon = appIcon,
                Text = "右键菜单工具箱 - 双泳道守护就绪",
                ContextMenuStrip = _menu,
                Visible = true
            };
            _tray.DoubleClick += (s, e) => LaunchSelf(HasActiveOrPending() ? "--queue" : "--center");
            _tray.BalloonTipClicked += OnBalloonClicked;

            UpdateTrayUi();

            new Thread(PipeListenLoop) { IsBackground = true }.Start();
            new Thread(LocalLaneLoop) { IsBackground = true }.Start();
            new Thread(CloudLaneLoop) { IsBackground = true }.Start();
            new Thread(UndoHashLoop) { IsBackground = true, Priority = ThreadPriority.BelowNormal }.Start();
            new Thread(InboxAutoMergeLoop) { IsBackground = true, Priority = ThreadPriority.BelowNormal }.Start();
            new Thread(CloudInboxSyncLoop) { IsBackground = true, Priority = ThreadPriority.BelowNormal }.Start();

            if (!_queue.LocalPaused) _wakeLocal.Set();
            if (!_queue.CloudPaused) _wakeCloud.Set();

            // 绑定资源管理器原生 Ctrl+C/X/V/Z/Y 智能安全接管钩子（仅文件列表生效，其他软件/重命名框零干扰）
            _explorerHook = new ExplorerShortcutHook();
            _explorerHook.HasPendingFastCopyUndo = () => _undoTree != null && _undoTree.Available && _undoTree.HasUndoableNodeCached();
            _explorerHook.HasPendingFastCopyRedo = () => _undoTree != null && _undoTree.Available && _undoTree.HasRedoableNodeCached();
            _explorerHook.OnExplorerCopyOrCut = isCut => UiInvoke(() => CaptureExplorerSelectionQuiet(isCut));
            _explorerHook.OnExplorerPaste = () => UiInvoke(ExecuteNativeExplorerPaste);
            _explorerHook.OnExplorerUndo = () => UiInvoke(ExecuteExplorerUndo);
            _explorerHook.OnExplorerRedo = () => UiInvoke(ExecuteExplorerRedo);
            _explorerHook.SetEnabled(_cfg.Settings.EnableFastCopy && _cfg.Settings.EnableExplorerCtrlTakeover);

            SyncUndoTreeWatchers();

            // 按设置启动 ClipGuard（剪贴板异常监控 + 网易 UU 远程回环自动断环）
            SyncClipGuardProcess(_cfg.Settings.EnableClipGuard, false);

            WriteLog("工具箱统一托盘守护已启动（热键=" + _hotkeys.SummaryStatus + "；ClipGuard=" + (_cfg.Settings.EnableClipGuard ? "开" : "关") + "）。");
        }

        static string GetDaemonLogPath()
        {
            return Path.Combine(AppPaths.LogDir, "daemon_" + DateTime.Now.ToString("yyyyMMdd") + ".log");
        }

        void WriteLog(string msg)
        {
            try
            {
                string line = string.Format("[{0}] {1}{2}", DateTime.Now.ToString("HH:mm:ss"), msg, Environment.NewLine);
                lock (_logLock)
                {
                    Directory.CreateDirectory(AppPaths.LogDir);
                    File.AppendAllText(GetDaemonLogPath(), line, Encoding.UTF8);
                }
            }
            catch { }
        }

        void LaunchSelf(string args)
        {
            try { Process.Start(new ProcessStartInfo(Application.ExecutablePath, args) { UseShellExecute = false }); } catch { }
        }

        bool HasActiveOrPending()
        {
            lock (_lock)
            {
                foreach (var it in _queue.Items)
                {
                    if (it.Status == "pending" || it.Status == "running" || it.Status == "compressing" || it.Status == "uploading")
                        return true;
                }
                return false;
            }
        }

        void OnBalloonClicked(object sender, EventArgs e)
        {
            if (!string.IsNullOrEmpty(_lastReceivedFilePath))
            {
                string fp = _lastReceivedFilePath;
                try
                {
                    if (File.Exists(fp))
                    {
                        Process.Start("explorer.exe", "/select,\"" + fp + "\"");
                        return;
                    }
                    string dir = Path.GetDirectoryName(fp);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    {
                        Process.Start("explorer.exe", "\"" + dir + "\"");
                        return;
                    }
                }
                catch { }
                LaunchSelf("--receive");
                return;
            }
            if (!string.IsNullOrEmpty(_lastCompletedUrl))
            {
                if (UiTheme.CopyTextSafe(_lastCompletedUrl))
                {
                    ShowBalloon("✔ 分享链接已复制",
                        string.Format("「{0}」\n{1}", FormatUtil.Ellipsis(_lastCompletedName, 36), FormatUtil.Ellipsis(_lastCompletedUrl, 80)),
                        ToolTipIcon.Info);
                }
                return;
            }
            LaunchSelf("--queue");
        }

        // ---------------------------------------------------------------- FastCopy 全局热键 (Alt+C/X/V)

        void CaptureExplorerSelection(bool isCut)
        {
            try
            {
                if (!ExplorerBridge.IsExplorerForeground()) return;
                var paths = ExplorerBridge.GetSelectedPaths();
                if (paths.Count == 0) return;
                _virtualClipPaths = paths;
                _virtualClipIsCut = isCut;
                _lastCompletedUrl = null;
                ShowBalloon(isCut ? "⚡ 已记录极速剪切" : "⚡ 已记录极速复制",
                    string.Format("共 {0} 项（按 Alt+V 在目标文件夹执行多线程{1}）", paths.Count, isCut ? "移动" : "复制"),
                    ToolTipIcon.Info);
            }
            catch { }
        }

        void ExecuteExplorerPaste()
        {
            try
            {
                if (!ExplorerBridge.IsExplorerForeground()) return;
                if (_virtualClipPaths == null || _virtualClipPaths.Count == 0) return;
                string dest = ExplorerBridge.GetCurrentFolder();
                if (string.IsNullOrEmpty(dest) || !Directory.Exists(dest)) return;

                var alive = new List<string>();
                foreach (string p in _virtualClipPaths)
                {
                    if (File.Exists(p) || Directory.Exists(p)) alive.Add(p);
                }
                if (alive.Count == 0) { ShowBalloon("工具箱提示", "记录的源路径已不存在", ToolTipIcon.Warning); return; }

                if (_cfg != null && _cfg.LocalUseFgWindow)
                {
                    string modeFlag = _virtualClipIsCut ? "--local-move" : "--local-copy";
                    LaunchSelf(modeFlag + " --dest " + FastCopyBridge.QuoteArg(dest) + " -- " + FastCopyBridge.JoinArgs(alive));
                }
                else
                {
                    EnqueueLocalTask(alive, dest, _virtualClipIsCut);
                }
                if (_virtualClipIsCut) _virtualClipPaths = new List<string>();
            }
            catch { }
        }

        void CaptureExplorerSelectionQuiet(bool isCut)
        {
            try
            {
                var paths = ExplorerBridge.GetSelectedPaths();
                if (paths.Count > 0)
                {
                    _virtualClipPaths = paths;
                    _virtualClipIsCut = isCut;
                }
            }
            catch { }
        }

        void ExecuteNativeExplorerPaste()
        {
            try
            {
                string dest = ExplorerBridge.GetCurrentFolder();
                // 非真实本地磁盘目录（如压缩包内、手机 MTP、回收站）：无缝归还系统原生 Ctrl+V
                if (string.IsNullOrEmpty(dest) || !Directory.Exists(dest))
                {
                    ExplorerShortcutHook.ReplayNativeCtrlV();
                    return;
                }

                List<string> files;
                bool isMove;
                if (!ExplorerShortcutHook.TryReadClipboardFiles(out files, out isMove) || files.Count == 0)
                {
                    ExplorerShortcutHook.ReplayNativeCtrlV();
                    return;
                }

                WriteLog(string.Format("[Ctrl+V 接管] FastCopy 接管{0} {1} 项 -> {2}", isMove ? "移动" : "复制", files.Count, dest));
                if (_cfg != null && _cfg.LocalUseFgWindow)
                {
                    string modeFlag = isMove ? "--local-move" : "--local-copy";
                    LaunchSelf(modeFlag + " --dest " + FastCopyBridge.QuoteArg(dest) + " -- " + FastCopyBridge.JoinArgs(files));
                }
                else
                {
                    EnqueueLocalTask(files, dest, isMove);
                    ShowBalloon(isMove ? "⚡ FastCopy 已接管移动" : "⚡ FastCopy 已接管复制",
                        string.Format("已接管 {0} 项 -> {1}", files.Count, Path.GetFileName(dest.TrimEnd('\\'))),
                        ToolTipIcon.Info);
                }
            }
            catch
            {
                ExplorerShortcutHook.ReplayNativeCtrlV();
            }
        }

        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        DateTime _lastCenterToggleUtc = DateTime.MinValue;
        DateTime _centerLaunchingUntilUtc = DateTime.MinValue;

        void ToggleControlCenter()
        {
            const uint WM_CLOSE = 0x0010;
            const int SW_RESTORE = 9;
            DateTime now = DateTime.UtcNow;
            if ((now - _lastCenterToggleUtc).TotalMilliseconds < 320) return;
            _lastCenterToggleUtc = now;

            try
            {
                var found = new List<IntPtr>();
                EnumWindows((hWnd, lp) =>
                {
                    if (!IsWindowVisible(hWnd)) return true;
                    var sb = new StringBuilder(128);
                    if (GetWindowText(hWnd, sb, sb.Capacity) > 0)
                    {
                        string title = sb.ToString();
                        if (title.StartsWith("右键菜单工具箱", StringComparison.Ordinal) && title.Contains("统一控制中心"))
                            found.Add(hWnd);
                    }
                    return true;
                }, IntPtr.Zero);

                if (found.Count > 0)
                {
                    _centerLaunchingUntilUtc = DateTime.MinValue;
                    IntPtr target = found[0];
                    IntPtr fg = GetForegroundWindow();
                    bool isMin = IsIconic(target);

                    // 仅当控制中心未最小化且本身就在最前台时，按 F10 才收起隐藏；
                    // 否则（最小化或被其他窗口遮挡）统一唤起到最顶层，避免误关闭。
                    if (!isMin && fg == target)
                    {
                        foreach (var h in found) PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    }
                    else
                    {
                        const uint SWP_NOMOVE = 0x0002;
                        const uint SWP_NOSIZE = 0x0001;
                        const uint SWP_SHOWWINDOW = 0x0040;
                        if (isMin) ShowWindow(target, SW_RESTORE);
                        SetWindowPos(target, new IntPtr(-1), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                        SetWindowPos(target, new IntPtr(-2), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                        BringWindowToTop(target);
                        SetForegroundWindow(target);
                    }
                    return;
                }

                // 若首个控制中心进程仍在冷启动建窗中，忽略延迟空窗期内的连续按键，防止弹出多个窗口
                if (now < _centerLaunchingUntilUtc) return;
                _centerLaunchingUntilUtc = now.AddSeconds(3.5);
                LaunchSelf("--center");
            }
            catch
            {
                if (now >= _centerLaunchingUntilUtc)
                {
                    _centerLaunchingUntilUtc = now.AddSeconds(3.5);
                    LaunchSelf("--center");
                }
            }
        }

        void ExecuteExplorerUndo()
        {
            try
            {
                if (!ExplorerBridge.IsExplorerForeground()) return;
                LaunchSelf("--undo");
            }
            catch { }
        }

        void ExecuteExplorerRedo()
        {
            try
            {
                if (!ExplorerBridge.IsExplorerForeground()) return;
                LaunchSelf("--redo");
            }
            catch { }
        }

        void ExecuteExplorerQuickUnlock()
        {
            try
            {
                if (!ExplorerBridge.IsExplorerForeground()) return;
                var paths = ExplorerBridge.GetSelectedPaths();
                if (paths.Count == 0)
                {
                    string cur = ExplorerBridge.GetCurrentFolder();
                    if (!string.IsNullOrEmpty(cur)) paths.Add(cur);
                }
                if (paths.Count == 0) return;
                RunQuickUnlockBackground(paths);
            }
            catch { }
        }

        void ExecuteExplorerQuickShred()
        {
            try
            {
                if (!ExplorerBridge.IsExplorerForeground()) return;
                var paths = ExplorerBridge.GetSelectedPaths();
                if (paths.Count == 0) return;
                LaunchSelf("--unlock-shred " + FastCopyBridge.JoinArgs(paths));
            }
            catch { }
        }

        void RunQuickUnlockBackground(List<string> targets)
        {
            _lastCompletedUrl = null;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                int totalLocks = 0;
                var killed = new List<string>();
                string needPanelTarget = null;
                foreach (string t in targets)
                {
                    var res = UnlockerEngine.QuickUnlock(t);
                    totalLocks += res.TotalLocks;
                    foreach (string k in res.KilledNames) if (!killed.Contains(k)) killed.Add(k);
                    if (res.NeedsInteractive && needPanelTarget == null) needPanelTarget = t;
                }

                string label = targets.Count == 1 ? Path.GetFileName(targets[0].TrimEnd('\\')) : (targets.Count + " 个目标");
                WriteLog(string.Format("[Unlocker 静默直通] 目标={0} 发现占用={1} 已释放={2}", label, totalLocks, killed.Count));

                if (needPanelTarget != null)
                {
                    ShowBalloon("⚠ 发现受保护/系统关键进程占用",
                        string.Format("「{0}」部分占用需手动确认或管理员提权，正在为您打开解锁面板...", FormatUtil.Ellipsis(label, 32)),
                        ToolTipIcon.Warning);
                    LaunchSelf("--unlock " + FastCopyBridge.QuoteArg(needPanelTarget));
                }
                else if (killed.Count > 0)
                {
                    ShowBalloon("✔ 已一键解除占用",
                        string.Format("「{0}」已结束占用进程：{1}", FormatUtil.Ellipsis(label, 30), string.Join(", ", killed.ToArray())),
                        ToolTipIcon.Info);
                }
                else
                {
                    ShowBalloon("✔ 当前未被占用",
                        string.Format("「{0}」未检测到普通进程锁定，可直接删除或重命名。", FormatUtil.Ellipsis(label, 34)),
                        ToolTipIcon.Info);
                }
            });
        }

        // ---------------------------------------------------------------- ClipGuard 守护与日志管理

        void ToggleClipGuardFromMenu()
        {
            bool on = _miClipGuard.Checked;
            _cfg = AppConfig.LoadUnified();
            _cfg.Settings.EnableClipGuard = on;
            _cfg.Settings.ClipGuardInit = true;
            _cfg.Settings.Save();
            SyncClipGuardProcess(on, true);
        }

        void SyncClipGuardProcess(bool enable, bool notify)
        {
            long myGen = Interlocked.Increment(ref _clipGuardGen);
            _clipGuardWanted = enable;

            lock (_cgLock)
            {
                // 先优雅停掉旧实例（因为 _clipGuardGen 已递增，旧实例的 Exited 回调会自动忽略，绝不会误触发重启循环）
                if (_clipGuardProc != null)
                {
                    try { if (!_clipGuardProc.HasExited) _clipGuardProc.Kill(); } catch { }
                    try { _clipGuardProc.Dispose(); } catch { }
                    _clipGuardProc = null;
                }
                foreach (var o in Process.GetProcessesByName("ClipGuard"))
                {
                    try { o.Kill(); } catch { }
                    finally { try { o.Dispose(); } catch { } }
                }

                if (!enable)
                {
                    _cgRapidCrashCount = 0;
                    WriteLog("ClipGuard 已停止。");
                    if (notify) ShowBalloon("ClipGuard 已停止", "已关闭剪贴板监控与自动断环。", ToolTipIcon.Info);
                    return;
                }

                try
                {
                    string cg = AppPaths.ClipGuardExe;
                    if (!File.Exists(cg))
                    {
                        WriteLog("未找到 ClipGuard.exe，跳过启动。");
                        UiInvoke(() => { _miClipGuard.Checked = false; });
                        if (notify) ShowBalloon("ClipGuard 缺失", "未找到 ClipGuard.exe，请重新运行安装编译。", ToolTipIcon.Warning);
                        return;
                    }

                    Thread.Sleep(120);
                    string args = string.Format("--log-dir {0} --parent-pid {1}",
                        FastCopyBridge.QuoteArg(AppPaths.LogDir), Process.GetCurrentProcess().Id);
                    var psi = new ProcessStartInfo(cg, args)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden,
                        WorkingDirectory = Directory.Exists(AppPaths.BinDir) ? AppPaths.BinDir : AppDomain.CurrentDomain.BaseDirectory
                    };
                    var proc = Process.Start(psi);
                    _cgLastStartUtc = DateTime.UtcNow;
                    if (proc != null)
                    {
                        proc.EnableRaisingEvents = true;
                        proc.Exited += (s, e) =>
                        {
                            // 仅当仍然是当前代次（非主动重载/停用导致退出）才判定为意外退出
                            if (Interlocked.Read(ref _clipGuardGen) != myGen) return;
                            if (_shutdownCts.IsCancellationRequested || !_clipGuardWanted) return;

                            double livedSec = (DateTime.UtcNow - _cgLastStartUtc).TotalSeconds;
                            if (livedSec >= 60.0) _cgRapidCrashCount = 0;
                            else _cgRapidCrashCount++;

                            if (_cgRapidCrashCount > 5)
                            {
                                WriteLog("ClipGuard 连续异常退出超过 5 次，已暂停自动重启（请查看 clipguard.log）。");
                                UiInvoke(() => { _miClipGuard.Checked = false; });
                                return;
                            }

                            int delaySec = _cgRapidCrashCount <= 1 ? 3 : (_cgRapidCrashCount == 2 ? 10 : 30);
                            WriteLog(string.Format("检测到 ClipGuard 意外退出（存活 {0:F1}s，第 {1} 次），{2} 秒后尝试自动重启...", livedSec, _cgRapidCrashCount, delaySec));
                            ThreadPool.QueueUserWorkItem(_ =>
                            {
                                Thread.Sleep(delaySec * 1000);
                                if (Interlocked.Read(ref _clipGuardGen) != myGen) return;
                                if (!_shutdownCts.IsCancellationRequested && _clipGuardWanted)
                                    SyncClipGuardProcess(true, false);
                            });
                        };
                    }
                    _clipGuardProc = proc;
                    WriteLog("ClipGuard 剪贴板守护 + UU自动断环已启动 pid=" + (_clipGuardProc != null ? _clipGuardProc.Id : 0));
                    if (notify) ShowBalloon("🛡 ClipGuard 已开启", "剪贴板异常监控 + 网易 UU 远程回环自动断环已启动。", ToolTipIcon.Info);
                }
                catch (Exception ex)
                {
                    WriteLog("启动 ClipGuard 失败：" + ex.Message);
                    UiInvoke(() => { _miClipGuard.Checked = false; });
                }
            }
        }

        void OpenLogFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                ShowBalloon("日志尚不存在", "尚未产生该日志：" + Path.GetFileName(path ?? ""), ToolTipIcon.Info);
                return;
            }
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
        }

        void OpenFolderSafe(string dir)
        {
            try { Directory.CreateDirectory(dir); Process.Start("explorer.exe", dir); } catch { }
        }

        void RunClipProbeOnce()
        {
            string probe = AppPaths.ClipProbeExe;
            if (!File.Exists(probe))
            {
                ShowBalloon("ClipProbe 缺失", "未找到 ClipProbe.exe。", ToolTipIcon.Warning);
                return;
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var psi = new ProcessStartInfo(probe)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        StandardOutputEncoding = Encoding.UTF8
                    };
                    using (var p = Process.Start(psi))
                    {
                        string outText = p.StandardOutput.ReadToEnd();
                        p.WaitForExit(5000);
                        string snapPath = Path.Combine(AppPaths.LogDir, "clipprobe_snapshot.txt");
                        File.WriteAllText(snapPath, outText, new UTF8Encoding(false));
                        Process.Start(new ProcessStartInfo(snapPath) { UseShellExecute = true });
                    }
                }
                catch (Exception ex) { ShowBalloon("快照失败", ex.Message, ToolTipIcon.Error); }
            });
        }

        void EnqueueLocalTask(List<string> sources, string destDir, bool isMove)
        {
            string display = sources.Count == 1
                ? Path.GetFileName(sources[0].TrimEnd('\\'))
                : string.Format("{0} 等 {1} 项", Path.GetFileName(sources[0].TrimEnd('\\')), sources.Count);

            var task = new TransferTaskItem
            {
                Id = Guid.NewGuid().ToString("N").Substring(0, 12),
                Lane = "local",
                Kind = isMove ? "move" : "copy",
                Sources = new List<string>(sources),
                DestDir = destDir,
                DisplayName = display,
                Status = "pending",
                Progress = 0,
                DetailText = "目标：" + destDir,
                AddedUtc = DateTime.UtcNow.ToString("o")
            };

            lock (_lock)
            {
                _queue.Items.Add(task);
                TransferQueueStore.Save(_queue);
            }
            _wakeLocal.Set();
            UpdateTrayUi();
            _lastCompletedUrl = null;
            ShowBalloon(isMove ? "⚡ 已加入本地移动队列" : "⚡ 已加入本地复制队列",
                string.Format("{0}\n→ {1}", FormatUtil.Ellipsis(display, 40), FormatUtil.Ellipsis(destDir, 44)),
                ToolTipIcon.Info);
        }

        // ---------------------------------------------------------------- NamedPipe 命令接收

        void PipeListenLoop()
        {
            var ser = new DataContractJsonSerializer(typeof(DaemonCommand));
            while (!_shutdownCts.IsCancellationRequested)
            {
                try
                {
                    using (var server = new NamedPipeServerStream(DaemonClient.PipeName, PipeDirection.InOut, 8,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
                    {
                        var ar = server.BeginWaitForConnection(null, null);
                        int idx = WaitHandle.WaitAny(new[] { ar.AsyncWaitHandle, _shutdownCts.Token.WaitHandle });
                        if (idx == 1) break;
                        server.EndWaitForConnection(ar);

                        byte[] lenBuf = new byte[4];
                        DaemonCommand cmd = null;
                        DaemonResponse resp = null;
                        if (ReadExact(server, lenBuf, 4))
                        {
                            int len = BitConverter.ToInt32(lenBuf, 0);
                            if (len > 0 && len < 4 * 1024 * 1024)
                            {
                                byte[] data = new byte[len];
                                if (ReadExact(server, data, len))
                                {
                                    using (var ms = new MemoryStream(data))
                                        cmd = (DaemonCommand)ser.ReadObject(ms);
                                    resp = HandleCommand(cmd);
                                }
                            }
                        }

                        if (cmd != null && cmd.ExpectJson)
                        {
                            var rSer = new DataContractJsonSerializer(typeof(DaemonResponse));
                            byte[] rPayload;
                            using (var rms = new MemoryStream())
                            {
                                rSer.WriteObject(rms, resp ?? new DaemonResponse { Ok = false, Message = "未返回响应" });
                                rPayload = rms.ToArray();
                            }
                            server.Write(BitConverter.GetBytes(rPayload.Length), 0, 4);
                            server.Write(rPayload, 0, rPayload.Length);
                            server.Flush();
                        }
                        else
                        {
                            byte[] ok = Encoding.ASCII.GetBytes("OK");
                            server.Write(ok, 0, 2);
                            server.Flush();
                        }
                    }
                }
                catch
                {
                    if (_shutdownCts.IsCancellationRequested) break;
                    Thread.Sleep(60);
                }
            }
        }

        static bool ReadExact(Stream s, byte[] buf, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = s.Read(buf, got, count - got);
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }

        DaemonResponse HandleCommand(DaemonCommand cmd)
        {
            var resp = new DaemonResponse { Ok = true, Available = _undoTree != null && _undoTree.Available };
            if (cmd == null || string.IsNullOrEmpty(cmd.Action))
            {
                resp.Ok = false;
                resp.Message = "无效命令";
                return resp;
            }
            string act = cmd.Action.ToLowerInvariant();
            WriteLog("收到管道命令：" + act);

            if (act == "prepare_local_op")
            {
                if (_undoTree == null || !_undoTree.Available)
                {
                    resp.Ok = false;
                    resp.Available = false;
                    resp.Message = _undoTree != null ? _undoTree.ProbeError : "UndoTree 未初始化";
                    return resp;
                }
                string opUuid, planPath, outPath, err;
                bool isMove = string.Equals(cmd.Kind, "move", StringComparison.OrdinalIgnoreCase);
                string validSource = NormalizeUndoSource(cmd.SourceTag);
                bool ok = _undoTree.PlanAndPrepareLocalTransfer(cmd.Files, cmd.DestDir, isMove, validSource,
                    out opUuid, out planPath, out outPath, out err);
                resp.Ok = ok;
                resp.Available = true;
                resp.OpUuid = opUuid;
                resp.PlanPath = planPath;
                resp.OutPath = outPath;
                resp.Message = err ?? "";
                return resp;
            }
            if (act == "mark_op_running")
            {
                if (_undoTree != null && _undoTree.Available && !string.IsNullOrEmpty(cmd.OpUuid))
                    _undoTree.MarkOperationRunning(cmd.OpUuid, cmd.Pid, cmd.StartedAt > 0 ? cmd.StartedAt : FileFingerprint.NowUnixMs());
                return resp;
            }
            if (act == "ingest_manifest")
            {
                if (_undoTree == null || !_undoTree.Available)
                {
                    resp.Ok = false;
                    resp.Message = "撤销树未就绪";
                    return resp;
                }
                var r = IngestAndCleanupManifest(cmd.OpUuid, cmd.PlanPath, cmd.OutPath);
                FillResponseFromExecResult(resp, r);
                return resp;
            }
            if (act == "undo_tree_undo")
            {
                if (_undoTree == null || !_undoTree.Available) { resp.Ok = false; resp.Available = false; resp.Message = "撤销树未启用"; return resp; }
                FillResponseFromExecResult(resp, _undoTree.UndoCurrent(ParseConflictMode(cmd.Mode), cmd.RelocateDir));
                SyncUndoTreeWatchers();
                return resp;
            }
            if (act == "undo_tree_redo")
            {
                if (_undoTree == null || !_undoTree.Available) { resp.Ok = false; resp.Available = false; resp.Message = "撤销树未启用"; return resp; }
                FillResponseFromExecResult(resp, _undoTree.RedoNext(ParseConflictMode(cmd.Mode), cmd.RelocateDir));
                SyncUndoTreeWatchers();
                return resp;
            }
            if (act == "undo_tree_jump")
            {
                if (_undoTree == null || !_undoTree.Available) { resp.Ok = false; resp.Available = false; resp.Message = "撤销树未启用"; return resp; }
                FillResponseFromExecResult(resp, _undoTree.JumpToNode(cmd.OpId, ParseConflictMode(cmd.Mode), cmd.RelocateDir));
                SyncUndoTreeWatchers();
                return resp;
            }
            if (act == "undo_tree_delete")
            {
                if (_undoTree == null || !_undoTree.Available) { resp.Ok = false; resp.Available = false; resp.Message = "撤销树未启用"; return resp; }
                FillResponseFromExecResult(resp, _undoTree.ExecuteDeleteToVault(cmd.Files, NormalizeUndoSource(cmd.SourceTag)));
                SyncUndoTreeWatchers();
                return resp;
            }
            if (act == "undo_tree_preview_vault")
            {
                if (_undoTree == null || !_undoTree.Available) { resp.Ok = false; resp.Available = false; resp.Message = "撤销树未启用"; return resp; }
                var snap = UndoTreeStore.LoadReadOnlySnapshot("", "");
                var p = _undoTree.PreviewVaultCleanup(cmd.IncludeOverCap);
                resp.Ok = true;
                resp.VaultFiles = (int)snap.VaultEntryCount;
                resp.VaultBytes = snap.VaultTotalBytes;
                resp.EligibleFiles = p.CandidateEntries;
                resp.EligibleBytes = p.ReclaimBytes;
                resp.Message = string.Format("Vault 共 {0} 项 ({1})，可清理 {2} 项 ({3})",
                    resp.VaultFiles, FormatUtil.FormatBytes(resp.VaultBytes), resp.EligibleFiles, FormatUtil.FormatBytes(resp.EligibleBytes));
                return resp;
            }
            if (act == "undo_tree_cleanup_vault")
            {
                if (_undoTree == null || !_undoTree.Available) { resp.Ok = false; resp.Available = false; resp.Message = "撤销树未启用"; return resp; }
                FillResponseFromExecResult(resp, _undoTree.ExecuteVaultCleanup(cmd.IncludeOverCap));
                return resp;
            }
            if (act == "undo_tree_batch")
            {
                if (_undoTree == null || !_undoTree.Available) { resp.Ok = false; resp.Available = false; resp.Message = "撤销树未启用"; return resp; }
                FillResponseFromExecResult(resp, _undoTree.ExecutePlannedBatch(
                    cmd.Kind, cmd.BatchTitle, cmd.DestDir, NormalizeUndoSource(cmd.SourceTag), cmd.BatchItems));
                SyncUndoTreeWatchers();
                return resp;
            }

            if (act == "enqueue_local" && cmd.Files != null && cmd.Files.Count > 0 && !string.IsNullOrEmpty(cmd.DestDir))
            {
                EnqueueLocalTask(cmd.Files, cmd.DestDir, string.Equals(cmd.Kind, "move", StringComparison.OrdinalIgnoreCase));
            }
            else if (act == "enqueue_cloud" && cmd.Files != null && cmd.Files.Count > 0)
            {
                _cfg = AppConfig.LoadUnified();
                int added = 0;
                string firstName = "";
                lock (_lock)
                {
                    foreach (string f in cmd.Files)
                    {
                        if (string.IsNullOrEmpty(f) || !File.Exists(f)) continue;
                        var fi = new FileInfo(f);
                        var item = new TransferTaskItem
                        {
                            Id = Guid.NewGuid().ToString("N").Substring(0, 12),
                            Lane = "cloud",
                            Kind = "upload",
                            Sources = new List<string> { f },
                            DisplayName = fi.Name,
                            TotalSize = fi.Length,
                            Days = cmd.Days > 0 ? cmd.Days : _cfg.DefaultDays,
                            Compress = cmd.Compress,
                            Preset = !string.IsNullOrEmpty(cmd.Preset) ? cmd.Preset : _cfg.FfmpegPreset,
                            Status = "pending",
                            Progress = 0,
                            DetailText = "等待云端泳道处理...",
                            AddedUtc = DateTime.UtcNow.ToString("o")
                        };
                        _queue.Items.Add(item);
                        if (string.IsNullOrEmpty(firstName)) firstName = fi.Name;
                        added++;
                    }
                    TransferQueueStore.Save(_queue);
                }
                if (added > 0)
                {
                    _wakeCloud.Set();
                    UpdateTrayUi();
                    _lastCompletedUrl = null;
                    ShowBalloon(added == 1 ? "☁ 已加入云端上传队列" : string.Format("☁ 已添加 {0} 个视频到云端队列", added),
                        FormatUtil.Ellipsis(firstName, 40) + "\n后台静默上传中（不影响本机极速复制）",
                        ToolTipIcon.Info);
                }
            }
            else if (act == "pause_lane")
            {
                SetLanePause(cmd.Lane, true);
            }
            else if (act == "resume_lane")
            {
                SetLanePause(cmd.Lane, false);
            }
            else if (act == "cancel" && !string.IsNullOrEmpty(cmd.TaskId))
            {
                lock (_lock)
                {
                    if (_cloudActiveTaskId == cmd.TaskId && _cloudActiveCts != null)
                        try { _cloudActiveCts.Cancel(); } catch { }
                    if (_localActiveTaskId == cmd.TaskId)
                    {
                        _localCancelRequested = true;
                        FastCopyBridge.CancelEngine();
                    }
                    foreach (var it in _queue.Items)
                    {
                        if (it.Id == cmd.TaskId && it.Status == "pending")
                        {
                            it.Status = "cancelled";
                            it.DetailText = "已取消";
                        }
                    }
                    TransferQueueStore.Save(_queue);
                }
                UpdateTrayUi();
            }
            else if (act == "retry")
            {
                bool wakeL = false, wakeC = false;
                lock (_lock)
                {
                    foreach (var it in _queue.Items)
                    {
                        bool match = (cmd.TaskId == "*" || it.Id == cmd.TaskId)
                            && (it.Status == "failed" || it.Status == "cancelled");
                        if (match)
                        {
                            it.Status = "pending";
                            it.Progress = 0;
                            it.Error = "";
                            it.SpeedText = "";
                            it.EtaText = "";
                            it.DetailText = "已重新排队";
                            if (it.Lane == "local") wakeL = true; else wakeC = true;
                        }
                    }
                    TransferQueueStore.Save(_queue);
                }
                if (wakeL) _wakeLocal.Set();
                if (wakeC) _wakeCloud.Set();
                UpdateTrayUi();
            }
            else if (act == "remove" && !string.IsNullOrEmpty(cmd.TaskId))
            {
                lock (_lock)
                {
                    if (_localActiveTaskId != cmd.TaskId && _cloudActiveTaskId != cmd.TaskId)
                    {
                        _queue.Items.RemoveAll(x => x.Id == cmd.TaskId);
                        TransferQueueStore.Save(_queue);
                    }
                }
                UpdateTrayUi();
            }
            else if (act == "clear_done")
            {
                lock (_lock)
                {
                    _queue.Items.RemoveAll(x => x.Status == "completed" || x.Status == "cancelled");
                    TransferQueueStore.Save(_queue);
                }
                UpdateTrayUi();
            }
            else if (act == "quick_unlock" && cmd.Files != null && cmd.Files.Count > 0)
            {
                RunQuickUnlockBackground(cmd.Files);
            }
            else if (act == "toggle_clipguard")
            {
                _cfg = AppConfig.LoadUnified();
                bool next = !_cfg.Settings.EnableClipGuard;
                _cfg.Settings.EnableClipGuard = next;
                _cfg.Settings.ClipGuardInit = true;
                _cfg.Settings.Save();
                UiInvoke(() => { _miClipGuard.Checked = next; });
                SyncClipGuardProcess(next, true);
            }
            else if (act == "reload_config")
            {
                _cfg = AppConfig.LoadUnified();
                UiInvoke(() =>
                {
                    _hotkeys.Apply(_cfg.Settings);
                    if (_explorerHook != null)
                        _explorerHook.SetEnabled(_cfg.Settings.EnableFastCopy && _cfg.Settings.EnableExplorerCtrlTakeover);
                    _miClipGuard.Checked = _cfg.Settings.EnableClipGuard;
                });
                SyncClipGuardProcess(_cfg.Settings.EnableClipGuard, false);
                SyncUndoTreeWatchers();
                WriteLog("已热重载配置：热键=" + _hotkeys.SummaryStatus
                    + "；Ctrl接管=" + (_cfg.Settings.EnableExplorerCtrlTakeover ? "开" : "关")
                    + "；ClipGuard=" + (_cfg.Settings.EnableClipGuard ? "开" : "关"));
            }
            else if (act == "quit")
            {
                UiInvoke(ShutdownNow);
            }
            return resp;
        }

        static string NormalizeUndoSource(string s)
        {
            if (s == "context_menu" || s == "ctrl_v" || s == "history" || s == "external" || s == "legacy_import" || s == "robocopy")
                return s;
            return "context_menu";
        }

        static ConflictResolutionMode ParseConflictMode(string mode)
        {
            if (string.Equals(mode, "force", StringComparison.OrdinalIgnoreCase)) return ConflictResolutionMode.Force;
            if (string.Equals(mode, "skip", StringComparison.OrdinalIgnoreCase)) return ConflictResolutionMode.SkipConflicts;
            if (string.Equals(mode, "relocate", StringComparison.OrdinalIgnoreCase)) return ConflictResolutionMode.Relocate;
            return ConflictResolutionMode.Strict;
        }

        static void FillResponseFromExecResult(DaemonResponse resp, UndoExecResult r)
        {
            if (r == null) { resp.Ok = false; resp.Message = "无执行结果"; return; }
            resp.Ok = r.Success;
            resp.HasConflict = r.HasConflict;
            resp.ConflictDetail = r.ConflictReason ?? "";
            resp.Message = r.Message ?? "";
            resp.DoneCount = r.AffectedItems;
        }

        UndoExecResult IngestAndCleanupManifest(string opUuid, string planPath, string outPath)
        {
            var r = _undoTree.IngestManifest(opUuid, outPath);
            if (r.Success)
            {
                try { if (!string.IsNullOrEmpty(outPath) && File.Exists(outPath)) File.Delete(outPath); } catch { }
                try { if (!string.IsNullOrEmpty(planPath) && File.Exists(planPath)) File.Delete(planPath); } catch { }
                SyncUndoTreeWatchers();
            }
            return r;
        }

        void SyncUndoTreeWatchers()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    bool wanted = _undoTree != null && _undoTree.Available && _cfg != null && _cfg.Settings.EnableFastCopy;
                    var targetDirs = wanted ? _undoTree.GetWatchedDirectories(20) : new List<string>();
                    var targetSet = new HashSet<string>(targetDirs, StringComparer.OrdinalIgnoreCase);

                    lock (_watchLock)
                    {
                        var toRemove = new List<string>();
                        foreach (var kv in _fsWatchers)
                        {
                            if (!targetSet.Contains(kv.Key) || !Directory.Exists(kv.Key))
                            {
                                try { kv.Value.EnableRaisingEvents = false; kv.Value.Dispose(); } catch { }
                                toRemove.Add(kv.Key);
                            }
                        }
                        foreach (string r in toRemove) _fsWatchers.Remove(r);

                        foreach (string d in targetDirs)
                        {
                            if (_fsWatchers.ContainsKey(d) || !Directory.Exists(d)) continue;
                            try
                            {
                                var w = new FileSystemWatcher(d)
                                {
                                    IncludeSubdirectories = false,
                                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                                    InternalBufferSize = 16384
                                };
                                w.Changed += (s, e) => OnWatchedFsEvent(e.FullPath, e.ChangeType.ToString());
                                w.Deleted += (s, e) => OnWatchedFsEvent(e.FullPath, "Deleted");
                                w.Created += (s, e) => OnWatchedFsEvent(e.FullPath, "Created");
                                w.Renamed += (s, e) =>
                                {
                                    OnWatchedFsEvent(e.OldFullPath, "RenamedFrom");
                                    OnWatchedFsEvent(e.FullPath, "RenamedTo");
                                };
                                w.EnableRaisingEvents = true;
                                _fsWatchers[d] = w;
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            });
        }

        void OnWatchedFsEvent(string fullPath, string changeKind)
        {
            if (_shutdownCts.IsCancellationRequested || _undoTree == null || !_undoTree.Available) return;
            if (UndoTreeStore.IsIgnoredExternalChangePath(fullPath) || _undoTree.IsPathSuppressed(fullPath)) return;

            lock (_watchLock)
            {
                _pendingFsEvents[fullPath] = changeKind;
                if (_fsDebounceTimer == null)
                    _fsDebounceTimer = new System.Threading.Timer(_ => FlushWatchedFsEvents(), null, 500, Timeout.Infinite);
                else
                    _fsDebounceTimer.Change(500, Timeout.Infinite);
            }
        }

        void FlushWatchedFsEvents()
        {
            Dictionary<string, string> batch;
            lock (_watchLock)
            {
                if (_pendingFsEvents.Count == 0) return;
                batch = new Dictionary<string, string>(_pendingFsEvents, StringComparer.OrdinalIgnoreCase);
                _pendingFsEvents.Clear();
            }

            bool insertedAny = false;
            foreach (var kv in batch)
            {
                string msg;
                if (_undoTree.InsertExternalBarrierIfImpacted(kv.Key, kv.Value, out msg))
                {
                    WriteLog("[UndoTree 外部变更屏障] " + msg);
                    insertedAny = true;
                    break; // 已插入屏障节点阻止穿越，后续同一批不再堆叠
                }
            }
            if (insertedAny) SyncUndoTreeWatchers();
        }

        void UndoHashLoop()
        {
            while (!_shutdownCts.IsCancellationRequested)
            {
                bool didWork = false;
                try
                {
                    if (_undoTree != null && _undoTree.Available)
                        didWork = _undoTree.ProcessOnePendingHash();
                }
                catch { }
                if (_shutdownCts.IsCancellationRequested) break;
                Thread.Sleep(didWork ? 120 : 4000);
            }
        }

        void ToggleLanePause(string lane)
        {
            bool cur;
            lock (_lock) cur = (lane == "local") ? _queue.LocalPaused : _queue.CloudPaused;
            SetLanePause(lane, !cur);
        }

        void SetLanePause(string lane, bool pause)
        {
            lock (_lock)
            {
                if (lane == "local" || lane == "all")
                {
                    _queue.LocalPaused = pause;
                    if (pause) FastCopyBridge.PauseEngine();
                    else { FastCopyBridge.ResumeEngine(); _wakeLocal.Set(); }
                }
                if (lane == "cloud" || lane == "all")
                {
                    _queue.CloudPaused = pause;
                    if (pause)
                    {
                        _cloudPauseGate.Reset();
                        if (_cloudUploadSw != null) _cloudUploadSw.Stop();
                    }
                    else
                    {
                        _cloudPauseGate.Set();
                        if (_cloudUploadSw != null) _cloudUploadSw.Start();
                        _wakeCloud.Set();
                    }
                }
                TransferQueueStore.Save(_queue);
            }
            UpdateTrayUi();
        }

        // ---------------------------------------------------------------- 泳道 1：本地磁盘极速传输 (FastCopyEngine)

        void LocalLaneLoop()
        {
            while (!_shutdownCts.IsCancellationRequested)
            {
                TransferTaskItem next = null;
                lock (_lock)
                {
                    if (!_queue.LocalPaused)
                    {
                        foreach (var it in _queue.Items)
                        {
                            if (it.Lane == "local" && it.Status == "pending") { next = it; break; }
                        }
                    }
                }
                if (next == null)
                {
                    _wakeLocal.WaitOne(1200);
                    continue;
                }
                ExecuteLocalTask(next);
            }
        }

        void ExecuteLocalTask(TransferTaskItem task)
        {
            lock (_lock)
            {
                _localActiveTaskId = task.Id;
                _localCancelRequested = false;
                task.Status = "running";
                task.Progress = 0;
                task.DetailText = "正在启动 FastCopy 多线程引擎...";
                TransferQueueStore.Save(_queue);
            }
            UpdateTrayUi();

            string opUuid = null, planPath = null, outPath = null;
            bool usingUndoTree = false;
            try
            {
                string engineExe = AppPaths.FastCopyEngineExe;
                if (!File.Exists(engineExe))
                    throw new FileNotFoundException("未找到 FastCopyEngine.exe，请先重新运行安装编译。", engineExe);

                var argList = new List<string>();
                if (_undoTree != null && _undoTree.Available)
                {
                    string planErr;
                    if (!_undoTree.PlanAndPrepareLocalTransfer(task.Sources, task.DestDir, task.Kind == "move", "context_menu",
                        out opUuid, out planPath, out outPath, out planErr))
                        throw new Exception(planErr ?? "预写 Undo Tree 操作计划失败");

                    usingUndoTree = true;
                    argList.Add("--plan-manifest");
                    argList.Add(planPath);
                    argList.Add("--out-manifest");
                    argList.Add(outPath);
                }
                else
                {
                    argList.Add(task.Kind == "move" ? "move" : "copy");
                    foreach (string s in task.Sources) argList.Add(s);
                    argList.Add(task.DestDir);
                }

                var psi = new ProcessStartInfo(engineExe, FastCopyBridge.JoinArgs(argList))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                var errBuf = new StringBuilder();
                using (var proc = Process.Start(psi))
                {
                    _localEngineProc = proc;
                    if (usingUndoTree)
                        _undoTree.MarkOperationRunning(opUuid, proc.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    proc.OutputDataReceived += (s, e) => { };
                    proc.ErrorDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) errBuf.AppendLine(e.Data); };
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();

                    bool pauseSentOnBoot = false;
                    while (!proc.WaitForExit(220))
                    {
                        if (_shutdownCts.IsCancellationRequested || _localCancelRequested)
                            FastCopyBridge.CancelEngine();

                        bool isPausedNow;
                        lock (_lock) isPausedNow = _queue.LocalPaused;
                        if (isPausedNow && !pauseSentOnBoot)
                        {
                            FastCopyBridge.PauseEngine();
                            pauseSentOnBoot = true;
                        }
                        else if (!isPausedNow)
                        {
                            pauseSentOnBoot = false;
                        }

                        var snap = FastCopyBridge.ReadProgress();
                        if (snap != null)
                        {
                            double frac = (snap.TotalBytes > 0)
                                ? Math.Min(1.0, (double)snap.CopiedBytes / snap.TotalBytes)
                                : (snap.TotalFiles > 0 ? Math.Min(1.0, (double)snap.FilesDone / snap.TotalFiles) : 0);
                            lock (_lock)
                            {
                                task.Progress = frac;
                                task.TotalSize = snap.TotalBytes > 0 ? snap.TotalBytes : task.TotalSize;
                                task.DoneSize = snap.CopiedBytes;
                                task.SpeedText = FormatUtil.FormatBytes(snap.SpeedBps) + "/s";
                                task.EtaText = snap.EtaMs >= 0 ? FormatUtil.FormatDuration(snap.EtaMs / 1000.0) : "--";
                                task.DetailText = string.Format("{0} / {1} → {2}",
                                    FormatUtil.FormatBytes(snap.CopiedBytes),
                                    snap.TotalBytes > 0 ? FormatUtil.FormatBytes(snap.TotalBytes) : "--",
                                    task.DestDir);
                                SaveQueueThrottled();
                            }
                            UpdateTrayUi();
                        }
                    }

                    int exitCode = proc.ExitCode;
                    _localEngineProc = null;

                    if (usingUndoTree)
                    {
                        var ingestRes = IngestAndCleanupManifest(opUuid, planPath, outPath);
                        if (!ingestRes.Success)
                            WriteLog("[UndoTree Ingest WARN] " + ingestRes.Message);
                    }

                    if (_localCancelRequested)
                    {
                        lock (_lock)
                        {
                            task.Status = "cancelled";
                            task.SpeedText = "";
                            task.EtaText = "";
                            task.DetailText = "已由用户取消";
                            TransferQueueStore.Save(_queue);
                        }
                        return;
                    }

                    if (exitCode != 0)
                        throw new Exception(errBuf.Length > 0 ? errBuf.ToString().Trim() : ("引擎返回错误码 " + exitCode));

                    var finalSnap = FastCopyBridge.ReadProgress();
                    lock (_lock)
                    {
                        task.Status = "completed";
                        task.Progress = 1.0;
                        task.SpeedText = finalSnap != null && finalSnap.SpeedBps > 0 ? (FormatUtil.FormatBytes(finalSnap.SpeedBps) + "/s") : "完成";
                        task.EtaText = "--";
                        task.DetailText = string.Format("✔ 已{0}至 {1}", task.Kind == "move" ? "移动" : "复制", task.DestDir);
                        task.FinishedUtc = DateTime.UtcNow.ToString("o");
                        TransferQueueStore.Save(_queue);
                    }
                    _lastCompletedUrl = null;
                    ShowBalloon(task.Kind == "move" ? "✔ 本地极速移动完成" : "✔ 本地极速复制完成",
                        string.Format("{0}\n→ {1}", FormatUtil.Ellipsis(task.DisplayName, 36), FormatUtil.Ellipsis(task.DestDir, 44)),
                        ToolTipIcon.Info);
                }
            }
            catch (Exception ex)
            {
                WriteLog("[LocalLane ERROR] " + ex.Message);
                lock (_lock)
                {
                    task.Status = "failed";
                    task.Error = ex.Message;
                    task.DetailText = "失败：" + FormatUtil.Ellipsis(ex.Message.Replace("\r", " ").Replace("\n", " "), 64);
                    TransferQueueStore.Save(_queue);
                }
                ShowBalloon("❌ 本地传输失败", FormatUtil.Ellipsis(ex.Message, 90), ToolTipIcon.Error);
            }
            finally
            {
                _localEngineProc = null;
                lock (_lock) _localActiveTaskId = null;
                UpdateTrayUi();
            }
        }

        // ---------------------------------------------------------------- 泳道 2：云端视频压缩与上传 (Altare U3)

        void CloudLaneLoop()
        {
            while (!_shutdownCts.IsCancellationRequested)
            {
                TransferTaskItem next = null;
                lock (_lock)
                {
                    if (!_queue.CloudPaused)
                    {
                        foreach (var it in _queue.Items)
                        {
                            if (it.Lane == "cloud" && it.Status == "pending") { next = it; break; }
                        }
                    }
                }
                if (next == null)
                {
                    _wakeCloud.WaitOne(1500);
                    continue;
                }
                ExecuteCloudTask(next);
            }
        }

        void ExecuteCloudTask(TransferTaskItem task)
        {
            var cfg = AppConfig.LoadUnified();
            if (!cfg.HasCloudCredentials())
            {
                lock (_lock)
                {
                    task.Status = "failed";
                    task.Error = "尚未配置 Altare 密钥，请先打开工具箱设置填写密钥";
                    task.DetailText = task.Error;
                    TransferQueueStore.Save(_queue);
                }
                ShowBalloon("云端上传失败", task.Error, ToolTipIcon.Error);
                UpdateTrayUi();
                return;
            }
            _cfg = cfg;

            var taskCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            lock (_lock)
            {
                _cloudActiveCts = taskCts;
                _cloudActiveTaskId = task.Id;
            }

            string tempCompressed = null;
            try
            {
                string filePath = (task.Sources != null && task.Sources.Count > 0) ? task.Sources[0] : "";
                if (!File.Exists(filePath))
                    throw new FileNotFoundException("本地源文件不存在", filePath);

                string actualPath = filePath;
                string uploadOrigName = task.DisplayName;
                long origSize = new FileInfo(filePath).Length;
                bool didCompress = false;
                string cmpNote = "";

                if (task.Compress && FormatUtil.IsVideoExtension(filePath))
                {
                    string ff = FfmpegCompressor.FindFfmpeg(cfg.FfmpegPath);
                    if (!string.IsNullOrEmpty(ff))
                    {
                        lock (_lock)
                        {
                            task.Status = "compressing";
                            task.Progress = 0;
                            task.DetailText = "FFmpeg 压缩准备中...";
                            TransferQueueStore.Save(_queue);
                        }
                        UpdateTrayUi();

                        var cmpRes = FfmpegCompressor.CompressVideo(
                            ff, filePath, task.Preset, _cloudPauseGate, taskCts.Token,
                            p =>
                            {
                                lock (_lock)
                                {
                                    task.Progress = p.Fraction >= 0 ? p.Fraction : 0;
                                    task.SpeedText = p.SpeedX > 0 ? string.Format("{0:F1}x", p.SpeedX) : "编码中";
                                    task.EtaText = p.EtaSec >= 0 ? FormatUtil.FormatDuration(p.EtaSec) : "--";
                                    task.DetailText = p.StatusText;
                                    SaveQueueThrottled();
                                }
                                UpdateTrayUi();
                            },
                            m => WriteLog("[FFmpeg] " + m));

                        if (cmpRes.UsedCompressed)
                        {
                            actualPath = cmpRes.OutputPath;
                            tempCompressed = cmpRes.OutputPath;
                            didCompress = true;
                            if (!uploadOrigName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                                uploadOrigName = Path.GetFileNameWithoutExtension(uploadOrigName) + ".mp4";
                        }
                        cmpNote = cmpRes.Summary;
                    }
                }

                long upSize = new FileInfo(actualPath).Length;
                var upSw = new Stopwatch();
                lock (_lock)
                {
                    _cloudUploadSw = upSw;
                    if (!_queue.CloudPaused) upSw.Start();
                    task.Status = "uploading";
                    task.TotalSize = upSize;
                    task.Progress = 0;
                    task.SpeedText = "--";
                    task.EtaText = "--";
                    task.DetailText = string.IsNullOrEmpty(cmpNote) ? "开始上传至 Altare U3..." : cmpNote;
                    TransferQueueStore.Save(_queue);
                }
                UpdateTrayUi();

                var s3 = new S3Client(cfg);
                string key = s3.UploadFile(
                    actualPath, uploadOrigName, task.Days, _cloudPauseGate, taskCts.Token,
                    (sent, total, st) =>
                    {
                        double elapsed = Math.Max(0.1, upSw.Elapsed.TotalSeconds);
                        double bps = sent / elapsed;
                        double eta = bps > 10 ? (total - sent) / bps : -1;
                        lock (_lock)
                        {
                            task.Progress = total > 0 ? Math.Min(1.0, (double)sent / total) : 1.0;
                            task.DoneSize = sent;
                            task.SpeedText = FormatUtil.FormatBytes((long)bps) + "/s";
                            task.EtaText = eta >= 0 ? FormatUtil.FormatDuration(eta) : "--";
                            task.DetailText = string.Format("{0} / {1} · {2}",
                                FormatUtil.FormatBytes(sent), FormatUtil.FormatBytes(total), st);
                            SaveQueueThrottled();
                        }
                        UpdateTrayUi();
                    },
                    m => WriteLog("[U3] " + m));

                var linkRes = ShortLinkService.BuildShareLink(cfg, s3, key, task.Days, m => WriteLog("[Link] " + m));
                HistoryStore.Upsert(new HistoryEntry
                {
                    Key = key,
                    OrigName = uploadOrigName,
                    Size = upSize,
                    OrigSize = origSize,
                    Days = task.Days,
                    Compressed = didCompress,
                    UploadedUtc = DateTime.UtcNow.ToString("o"),
                    LastUrl = linkRes.RawPresigned,
                    ShortUrl = linkRes.ShareUrl
                });

                lock (_lock)
                {
                    task.Status = "completed";
                    task.Progress = 1.0;
                    task.DoneSize = upSize;
                    task.CloudKey = key;
                    task.ShareUrl = linkRes.ShareUrl;
                    task.RawUrl = linkRes.RawPresigned;
                    task.SpeedText = "完成";
                    task.EtaText = "--";
                    task.DetailText = linkRes.Note;
                    task.FinishedUtc = DateTime.UtcNow.ToString("o");
                    TransferQueueStore.Save(_queue);
                }

                _lastCompletedUrl = linkRes.ShareUrl;
                _lastCompletedName = uploadOrigName;
                if (cfg.DaemonAutoCopy)
                    UiInvoke(() => UiTheme.CopyTextSafe(linkRes.ShareUrl));

                ShowBalloon("✔ 云端视频上传完成",
                    string.Format("「{0}」\n{1}\n{2}",
                        FormatUtil.Ellipsis(uploadOrigName, 36),
                        FormatUtil.Ellipsis(linkRes.ShareUrl, 72),
                        cfg.DaemonAutoCopy ? "（链接已自动复制到剪贴板）" : "（点击本气泡即可复制链接）"),
                    ToolTipIcon.Info);
            }
            catch (OperationCanceledException)
            {
                lock (_lock)
                {
                    task.Status = _shutdownCts.IsCancellationRequested ? "pending" : "cancelled";
                    task.SpeedText = "";
                    task.EtaText = "";
                    task.DetailText = _shutdownCts.IsCancellationRequested ? "守护退出暂停，下次继续" : "已取消（残片已清理）";
                    TransferQueueStore.Save(_queue);
                }
            }
            catch (Exception ex)
            {
                WriteLog("[CloudLane ERROR] " + ex.Message);
                lock (_lock)
                {
                    task.Status = "failed";
                    task.Error = ex.Message;
                    task.SpeedText = "";
                    task.EtaText = "";
                    task.DetailText = "失败：" + FormatUtil.Ellipsis(ex.Message.Replace("\r", " ").Replace("\n", " "), 64);
                    TransferQueueStore.Save(_queue);
                }
                ShowBalloon("❌ 云端上传失败", FormatUtil.Ellipsis(ex.Message, 90), ToolTipIcon.Error);
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempCompressed)) FfmpegCompressor.TryDelete(tempCompressed);
                lock (_lock) { _cloudUploadSw = null; _cloudActiveCts = null; _cloudActiveTaskId = null; }
                taskCts.Dispose();
                UpdateTrayUi();
            }
        }

        void SaveQueueThrottled()
        {
            long now = Environment.TickCount;
            if (Math.Abs(now - _lastSaveTick) < 350) return;
            _lastSaveTick = now;
            TransferQueueStore.Save(_queue);
        }

        void UpdateTrayUi()
        {
            int localPending = 0, cloudPending = 0;
            TransferTaskItem activeL = null, activeC = null;
            bool lPaused, cPaused;
            lock (_lock)
            {
                lPaused = _queue.LocalPaused;
                cPaused = _queue.CloudPaused;
                foreach (var it in _queue.Items)
                {
                    bool live = (it.Status == "pending" || it.Status == "running" || it.Status == "compressing" || it.Status == "uploading");
                    if (!live) continue;
                    if (it.Lane == "local")
                    {
                        localPending++;
                        if (it.Status == "running") activeL = it.Clone();
                    }
                    else
                    {
                        cloudPending++;
                        if (it.Status == "compressing" || it.Status == "uploading") activeC = it.Clone();
                    }
                }
            }

            UiInvoke(() =>
            {
                if (_tray == null) return;
                string pauseLText = lPaused ? "▶ 继续本地磁盘泳道" : "⏸ 暂停本地磁盘泳道";
                string pauseCText = cPaused ? "▶ 继续云端上传泳道" : "⏸ 暂停云端上传泳道";
                if (_miPauseLocal.Text != pauseLText) _miPauseLocal.Text = pauseLText;
                if (_miPauseCloud.Text != pauseCText) _miPauseCloud.Text = pauseCText;

                int total = localPending + cloudPending;
                string qText = total > 0
                    ? string.Format("📥 查看双泳道传输队列（本地 {0} / 云端 {1}）", localPending, cloudPending)
                    : "📥 查看双泳道传输队列";
                if (qText != _lastQueueMenuText) { _lastQueueMenuText = qText; _miQueue.Text = qText; }

                var parts = new List<string>();
                if (activeL != null)
                    parts.Add(string.Format("本地{0:P0} {1}", activeL.Progress, activeL.SpeedText ?? ""));
                if (activeC != null)
                    parts.Add(string.Format("云端{0:P0} {1}", activeC.Progress, activeC.SpeedText ?? ""));

                string statusText;
                string tip;
                if (parts.Count > 0)
                {
                    string joined = string.Join(" | ", parts.ToArray());
                    statusText = "运行中：" + joined;
                    tip = "工具箱 " + joined;
                }
                else
                {
                    statusText = "状态：双泳道空闲（Alt+C/X/V · 右键可用）";
                    tip = "右键菜单工具箱 - 双泳道守护就绪";
                }
                if (statusText != _lastStatusMenuText) { _lastStatusMenuText = statusText; _miStatus.Text = statusText; }
                if (tip.Length > 60) tip = tip.Substring(0, 60);
                if (tip != _lastTrayTip) { _lastTrayTip = tip; _tray.Text = tip; }
            });
        }

        void ShowBalloon(string title, string body, ToolTipIcon icon)
        {
            UiInvoke(() =>
            {
                try
                {
                    _tray.BalloonTipTitle = title;
                    _tray.BalloonTipText = body;
                    _tray.BalloonTipIcon = icon;
                    _tray.ShowBalloonTip(4000);
                }
                catch { }
            });
        }

        void ExitDaemon()
        {
            if (HasActiveOrPending())
            {
                var r = MessageBox.Show("双泳道队列仍有正在进行或排队的任务。\n确定退出托盘守护吗？",
                    "右键菜单工具箱", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
            }
            ShutdownNow();
        }

        void ShutdownNow()
        {
            _shutdownCts.Cancel();
            try { if (_cloudActiveCts != null) _cloudActiveCts.Cancel(); } catch { }
            FastCopyBridge.CancelEngine();
            _cloudPauseGate.Set();
            _wakeLocal.Set();
            _wakeCloud.Set();
            try { SyncClipGuardProcess(false, false); } catch { }
            try { if (_explorerHook != null) _explorerHook.Dispose(); } catch { }
            lock (_watchLock)
            {
                try { if (_fsDebounceTimer != null) _fsDebounceTimer.Dispose(); } catch { }
                foreach (var w in _fsWatchers.Values) { try { w.EnableRaisingEvents = false; w.Dispose(); } catch { } }
                _fsWatchers.Clear();
            }
            try { _hotkeys.Dispose(); } catch { }
            try { _tray.Visible = false; _tray.Dispose(); } catch { }
            ExitThread();
        }

        void UiInvoke(Action act)
        {
            try
            {
                if (_invoker != null && !_invoker.IsDisposed && _invoker.IsHandleCreated)
                    _invoker.BeginInvoke(act);
            }
            catch { }
        }

        void InboxAutoMergeLoop()
        {
            var failedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (!_shutdownCts.IsCancellationRequested)
            {
                try
                {
                    if (_shutdownCts.Token.WaitHandle.WaitOne(5000)) break;
                    var devCfg = DeviceTransferConfig.Load();
                    var roots = new List<KeyValuePair<string, bool>>(); // dir, isOneDriveLocal
                    if (!string.IsNullOrEmpty(devCfg.InboxDir) && Directory.Exists(devCfg.InboxDir))
                    {
                        foreach (string sub in Directory.GetDirectories(devCfg.InboxDir, "_parts_*"))
                            roots.Add(new KeyValuePair<string, bool>(sub, false));
                    }
                    if (!string.IsNullOrEmpty(devCfg.OneDriveInboxDir) && Directory.Exists(devCfg.OneDriveInboxDir))
                    {
                        foreach (string sub in Directory.GetDirectories(devCfg.OneDriveInboxDir))
                        {
                            string bn = Path.GetFileName(sub);
                            if (string.Equals(bn, "_devices", StringComparison.OrdinalIgnoreCase)) continue;
                            roots.Add(new KeyValuePair<string, bool>(sub, true));
                        }
                    }

                    foreach (var pair in roots)
                    {
                        string dir = pair.Key;
                        bool isOdLocal = pair.Value;
                        if (_shutdownCts.IsCancellationRequested) break;
                        string[] manifests = new string[0];
                        try { manifests = Directory.GetFiles(dir, "*.tbmanifest.json"); } catch { }
                        foreach (string mfPath in manifests)
                        {
                            if (failedSet.Contains(mfPath)) continue;
                            try
                            {
                                var mf = ChunkStreamEngine.LoadManifest(mfPath);
                                // 关键隔离：OneDrive 同步目录里，本机发出的分卷绝不能被自己当收件合并删掉
                                if (isOdLocal && !string.IsNullOrEmpty(mf.SenderDeviceId)
                                    && string.Equals(mf.SenderDeviceId, devCfg.DeviceId, StringComparison.OrdinalIgnoreCase))
                                    continue;
                                if (isOdLocal && !string.IsNullOrEmpty(mf.TargetDeviceId)
                                    && !string.Equals(mf.TargetDeviceId, "ALL", StringComparison.OrdinalIgnoreCase)
                                    && !string.Equals(mf.TargetDeviceId, devCfg.DeviceId, StringComparison.OrdinalIgnoreCase))
                                    continue;

                                string notReady;
                                if (!ChunkStreamEngine.VerifyPartsReadyToMerge(mf, dir, out notReady)) continue;

                                string outFile = ChunkStreamEngine.MergeAndVerify(mf, dir, devCfg.InboxDir, devCfg.DeletePartsAfterMerge, _shutdownCts.Token, null);
                                if (devCfg.DeletePartsAfterMerge)
                                {
                                    try { if (File.Exists(mfPath)) File.Delete(mfPath); } catch { }
                                    try { if (Directory.GetFiles(dir).Length == 0 && Directory.GetDirectories(dir).Length == 0) Directory.Delete(dir, false); } catch { }
                                }
                                DeviceTransferConfig.MarkReceivedAndSave(mf.TransferId);
                                DeviceInboxStatusFile.UpsertRecord(new DeviceInboxLiveRecord
                                {
                                    TransferId = mf.TransferId ?? Path.GetFileNameWithoutExtension(mfPath),
                                    FileName = mf.FileName,
                                    TotalBytes = mf.TotalBytes,
                                    SenderName = mf.SenderDeviceName ?? "同步盘设备",
                                    Channel = mf.Channel ?? "onedrive_local",
                                    Status = "done",
                                    Percent = 100,
                                    Message = "✔ 已通过 SHA-256 校验落盘收件箱",
                                    OutputPath = outFile
                                });
                                WriteLog("[InboxMerge] 自动合并完成并校验 SHA-256：" + outFile);
                                _lastCompletedUrl = null;
                                _lastReceivedFilePath = outFile;
                                ShowBalloon("📦 设备直传自动合并完成（点击定位文件）",
                                    Path.GetFileName(outFile) + "\n保存位置：" + outFile, ToolTipIcon.Info);
                            }
                            catch (Exception ex)
                            {
                                if (ex.Message != null && ex.Message.Contains("SHA-256"))
                                {
                                    failedSet.Add(mfPath);
                                    WriteLog("[InboxMerge ERROR] " + mfPath + ": " + ex.Message);
                                }
                                else
                                {
                                    WriteLog("[InboxMerge WARN] 合并暂未完成或异常（下次巡检重试）" + Path.GetFileName(mfPath) + ": " + ex.Message);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    WriteLog("[InboxMerge LOOP ERROR] " + ex.Message);
                }
            }
        }

        void CloudInboxSyncLoop()
        {
            // 启动延迟 4 秒再开始云端心跳与巡检，避免抢占启动资源
            if (_shutdownCts.Token.WaitHandle.WaitOne(4000)) return;

            var retryCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var nextRetryUtc = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            DateTime lastHeartbeatUtc = DateTime.MinValue;

            while (!_shutdownCts.IsCancellationRequested)
            {
                int pollSec = 15;
                try
                {
                    var devCfg = DeviceTransferConfig.Load();
                    pollSec = Math.Max(8, Math.Min(300, devCfg.PollIntervalSeconds));
                    var appCfg = AppConfig.LoadUnified();
                    var hubCfg = ProxyHubConfig.Load();
                    var readyChannels = CloudDeviceInboxEngine.ListReadyCloudChannels(appCfg);

                    // 每 3 分钟在所有已登录云端渠道登记一次本机名片，供对端直接选择设备发送
                    if ((DateTime.UtcNow - lastHeartbeatUtc).TotalMinutes >= 3)
                    {
                        CloudDeviceInboxEngine.HeartbeatAllReadyChannels(appCfg, hubCfg, devCfg);
                        lastHeartbeatUtc = DateTime.UtcNow;
                    }

                    if (!devCfg.IsAutoReceiveEnabled)
                    {
                        DeviceInboxStatusFile.UpdatePollNote("自动静默接收已关闭（可在收件箱手动拉取）");
                    }
                    else if (readyChannels.Count == 0)
                    {
                        DeviceInboxStatusFile.UpdatePollNote("尚未绑定 Google Drive / OneDrive / S3 账号");
                    }
                    else
                    {
                        var polledNames = new List<string>();
                        foreach (string ch in readyChannels)
                        {
                            if (_shutdownCts.IsCancellationRequested) break;
                            polledNames.Add(CloudDeviceInboxEngine.GetChannelDisplayName(ch));
                            List<CloudInboxItem> pending;
                            try
                            {
                                pending = CloudDeviceInboxEngine.ListPendingManifests(ch, appCfg, hubCfg, devCfg);
                            }
                            catch (Exception ex)
                            {
                                WriteLog(string.Format("[CloudInbox] 巡检 {0} 失败：{1}", ch, ex.Message));
                                continue;
                            }

                            foreach (var item in pending)
                            {
                                if (_shutdownCts.IsCancellationRequested) break;
                                if (item == null || item.Manifest == null) continue;
                                if (item.IsMine || !item.IsForMe || item.AlreadyReceived) continue;

                                string tid = item.Manifest.TransferId ?? "";
                                if (string.IsNullOrEmpty(tid)) continue;

                                DateTime notBefore;
                                if (nextRetryUtc.TryGetValue(tid, out notBefore) && DateTime.UtcNow < notBefore) continue;
                                int fails;
                                retryCounts.TryGetValue(tid, out fails);

                                string sender = string.IsNullOrEmpty(item.Manifest.SenderDeviceName) ? "另一台设备" : item.Manifest.SenderDeviceName;
                                WriteLog(string.Format("[CloudInbox] 发现新直传任务：[{0}] {1} ({2}) 来自 {3}",
                                    ch, item.Manifest.FileName, FormatUtil.FormatBytes(item.Manifest.TotalBytes), sender));
                                ShowBalloon("📥 收到来自 " + sender + " 的直传文件",
                                    string.Format("{0} ({1})\n正在后台静默下载并校验合并...",
                                        item.Manifest.FileName, FormatUtil.FormatBytes(item.Manifest.TotalBytes)),
                                    ToolTipIcon.Info);

                                try
                                {
                                    string outFile = CloudDeviceInboxEngine.DownloadAndMergeItem(item, appCfg, hubCfg, devCfg, _shutdownCts.Token, null);
                                    retryCounts.Remove(tid);
                                    nextRetryUtc.Remove(tid);

                                    if (!string.IsNullOrEmpty(outFile))
                                    {
                                        WriteLog("[CloudInbox] 自动静默接收并合并完成：" + outFile);
                                        _lastCompletedUrl = null;
                                        _lastReceivedFilePath = outFile;
                                        ShowBalloon("✅ 设备直传已自动接收（点击定位文件）",
                                            string.Format("{0}\n来自：{1}\n完整路径：{2}",
                                                Path.GetFileName(outFile), sender, outFile),
                                            ToolTipIcon.Info);
                                    }
                                    else
                                    {
                                        WriteLog("[CloudInbox] 已静默推送到 IDM 队列：" + item.Manifest.FileName);
                                        ShowBalloon("🚀 已自动加入 IDM 下载队列",
                                            item.Manifest.FileName + "\n下载完成后将自动校验合并到收件箱。",
                                            ToolTipIcon.Info);
                                    }
                                }
                                catch (OperationCanceledException) { break; }
                                catch (Exception ex)
                                {
                                    fails++;
                                    bool hitCooldown = (fails >= 3);
                                    int waitSec = hitCooldown ? 300 : (fails == 1 ? 30 : 90);
                                    // 达到 3 次失败后进入 5 分钟冷却并重置计数，切节点/网络恢复后可自动继续拉取，绝不永久拉黑
                                    retryCounts[tid] = hitCooldown ? 0 : fails;
                                    nextRetryUtc[tid] = DateTime.UtcNow.AddSeconds(waitSec);
                                    WriteLog(string.Format("[CloudInbox ERROR] 接收 {0} 失败（第 {1} 次，{2}s 后自动重试）：{3}", item.Manifest.FileName, fails, waitSec, ex.Message));
                                    DeviceInboxStatusFile.UpsertRecord(new DeviceInboxLiveRecord
                                    {
                                        TransferId = tid,
                                        FileName = item.Manifest.FileName,
                                        TotalBytes = item.Manifest.TotalBytes,
                                        SenderName = sender,
                                        Channel = ch,
                                        Status = "error",
                                        Percent = 0,
                                        Message = (hitCooldown ? "网络波动，5 分钟后自动重试（也可手动重下）：" : string.Format("下载失败（{0}/3，{1}秒后重试）：", fails, waitSec)) + ex.Message
                                    });
                                    if (fails == 1 || hitCooldown)
                                    {
                                        ShowBalloon("⚠ 设备直传自动接收受网络波动中断",
                                            item.Manifest.FileName + "\n原因：" + ex.Message +
                                            (hitCooldown ? "\n网络恢复后 5 分钟内会自动重试，或打开「云端收件箱」立即手动重下。" : "\n30 秒后将自动重试。"),
                                            ToolTipIcon.Warning);
                                    }
                                }
                            }
                        }
                        DeviceInboxStatusFile.UpdatePollNote("已自动巡检：" + string.Join(" / ", polledNames.ToArray()));
                    }
                }
                catch (Exception ex)
                {
                    WriteLog("[CloudInbox LOOP ERROR] " + ex.Message);
                }

                if (_shutdownCts.Token.WaitHandle.WaitOne(pollSec * 1000)) break;
            }
        }
    }
}
