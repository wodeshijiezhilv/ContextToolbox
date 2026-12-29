// MainCenterForm.cs
// 右键菜单工具箱（ContextToolbox）四页签一站式控制中心：
//   Tab 1 [📥 双泳道传输队列]  ：左侧本地 FastCopy 磁盘泳道 + 右侧 Altare 云端泳道，互不阻塞、统一监控与操控
//   Tab 2 [☁ Altare 云端管理] ：10GB 空间配额、原文件名还原、FFmpeg 压缩选项、复制/续签链接、试播、批量删除、清理残片
//   Tab 3 [↩ 本地历史与撤销]  ：查看 FastCopyEngine 复制/移动记录 + 一键安全撤销 + 快捷发起本地极速复制/移动
//   Tab 4 [🔓 解锁与快捷工具] ：Unlocker 占用解锁快捷入口 + 文件 MD5/SHA256 校验 + 已启用模块与热键状态一览
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ContextToolbox
{
    internal class MainCenterForm : Form
    {
        AppConfig _cfg;
        readonly string _initialMode;

        // 顶部统一状态栏
        Panel _topBar;
        Label _lblApp;
        Panel _searchHost;
        TextBox _txtTopSearch;
        Button _btnDeviceTransfer;
        Button _btnAccountSync;
        Button _btnStartDaemon;
        Button _btnCheckUpdate;
        Button _btnSettings;
        readonly bool _justUpgraded;

        TabControl _tabs;
        TabPage _tabOverview, _tabQueue, _tabCloud, _tabHistory, _tabTools, _tabProxyHub;
        ProxyHubControl _proxyHubCtrl;

        // --- Tab 0: 功能总览
        Label _lblOvHealth, _lblOvFastCopyDesc, _lblOvCloudDesc, _lblOvUnlockerDesc, _lblOvToolsDesc;
        CheckBox _chkOvFastCopy, _chkOvLocalFg, _chkOvCloud, _chkOvUnlocker, _chkOvClipGuard, _chkOvQuickTools, _chkOvTopCopyPath;
        Button _btnOvCloudMgr, _btnOvHistory, _btnOvCleanLegacy;
        bool _suppressOverviewEvents;

        // --- Tab 1: 双泳道队列
        Label _lblLocalTitle, _lblLocalMetrics;
        SmoothProgressBar _barLocal;
        Button _btnPauseLocal;

        Label _lblCloudTitle, _lblCloudMetrics;
        SmoothProgressBar _barCloud;
        Button _btnPauseCloud;

        ComboBox _cboLaneFilter;
        DoubleBufferedListView _qList;
        Button _btnQCopy, _btnQOpen, _btnQRetry, _btnQCancel, _btnQClearDone;
        Label _lblQFooter;
        System.Windows.Forms.Timer _pollTimer;
        TransferQueueFile _lastQueue;
        bool _wasCloudRunning;
        bool _wasLocalRunning;
        bool? _lastDaemonRunning;
        string _lastQueueFileStamp;
        int _lastRenderedFilter = -1;

        // --- Tab 2: 云端存储管理
        SmoothProgressBar _quotaBar;
        Label _lblQuotaText;
        ComboBox _cboCloudProvider;
        readonly List<string> _cloudProviderIds = new List<string>();
        bool _suppressCloudProviderSwitch;
        ComboBox _cboDays, _cboPreset, _cboFilterDays;
        CheckBox _chkCompress;
        TextBox _txtSearch;
        DoubleBufferedListView _cloudList;
        Button _btnCloudRefresh, _btnCleanParts, _btnCloudCopy, _btnCloudOpen, _btnCloudDetail, _btnCloudDelete;
        Label _lblCloudFooter;
        List<S3ObjectItem> _cloudItems = new List<S3ObjectItem>();
        CancellationTokenSource _cloudCts;
        int _cloudSortCol = 3;
        bool _cloudSortAsc = false;

        // --- Tab 3: 撤销树与本地历史
        Label _lblUndoPointer;
        Button _btnUndoNode, _btnRedoNode, _btnJumpNode, _btnVaultClean, _btnUndoDetail;
        TextBox _txtUndoSearch;
        ComboBox _cboUndoFilter;
        DoubleBufferedListView _undoList;
        Label _lblHistStatus;
        UndoTreeSnapshot _lastUndoSnap;
        System.Windows.Forms.Timer _undoSearchDebounce;

        // --- Tab 4: 解锁、ClipGuard 监控与快捷工具
        TextBox _txtToolTarget;
        TextBox _txtHashResult;
        Label _lblClipGuardState;
        Button _btnToggleClipGuard;
        Label _lblModuleSummary;

        public MainCenterForm(AppConfig cfg, int initialTabIndex)
            : this(cfg, initialTabIndex == 1 ? "cloud" : "queue") { }

        public MainCenterForm(AppConfig cfg, string initialMode)
            : this(cfg, initialMode, false) { }

        public MainCenterForm(AppConfig cfg, string initialMode, bool justUpgraded)
        {
            _cfg = cfg ?? AppConfig.LoadUnified();
            _initialMode = (initialMode ?? "center").ToLowerInvariant();
            _justUpgraded = justUpgraded;
            InitializeUi();
            Shown += (s, e) =>
            {
                SyncModuleVisibility();
                if (_initialMode == "queue" && _tabs.TabPages.Contains(_tabQueue))
                    _tabs.SelectedTab = _tabQueue;
                else if (_initialMode == "cloud" && _tabs.TabPages.Contains(_tabCloud))
                    _tabs.SelectedTab = _tabCloud;
                else if (_initialMode == "history" && _tabs.TabPages.Contains(_tabHistory))
                    _tabs.SelectedTab = _tabHistory;
                else if (_initialMode == "proxy-hub" && _tabs.TabPages.Contains(_tabProxyHub))
                    _tabs.SelectedTab = _tabProxyHub;
                else if (_tabs.TabPages.Contains(_tabOverview))
                    _tabs.SelectedTab = _tabOverview;

                PollQueueOnce();
                LayoutTopBar();
                _pollTimer.Start();
                if (_cfg.Settings.EnableAltare && _cfg.HasCloudCredentials()) RefreshCloudListAsync();
                if (_cfg.Settings.EnableFastCopy) RefreshLocalHistoryAsync();
                RefreshModuleSummary();

                if (_justUpgraded)
                {
                    ModernDialog.Show(this, "无损升级完成",
                        string.Format("右键菜单工具箱已无损升级至 v{0}！\n\n全部本机设置、S3 / OAuth 账号密钥、SQLite 台账与已下载组件均已完整保留。",
                            AppVersionInfo.Version),
                        ModernDialogType.Success);
                }
                else
                {
                    bool autoUpd = !_cfg.Settings.AutoCheckUpdates.HasValue || _cfg.Settings.AutoCheckUpdates.Value;
                    long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    if (autoUpd && nowUnix - _cfg.Settings.LastUpdateCheckUnix >= 86400)
                    {
                        ThreadPool.QueueUserWorkItem(_ =>
                        {
                            Thread.Sleep(2500);
                            if (!IsDisposed && IsHandleCreated) AutoUpdateEngine.CheckAndShowDialog(this, true);
                        });
                    }
                }
            };
        }

        void InitializeUi()
        {
            SuspendLayout();
            DoubleBuffered = true;
            UiTheme.ApplyFormBase(this);
            Text = string.Format("右键菜单工具箱 v{0} — 统一控制中心（FastCopy · S3 云存储 · Unlocker · 代理中心）", AppVersionInfo.Version);
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(980, 660);
            ClientSize = new Size(1060, 720);
            AllowDrop = true;
            DragEnter += (s, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            DragDrop += OnFormDragDrop;
            FormClosing += (s, e) =>
            {
                try { if (_pollTimer != null) _pollTimer.Stop(); } catch { }
                try { if (_cloudCts != null) _cloudCts.Cancel(); } catch { }
            };

            // 顶部统一标题条（右侧按钮动态排版 + 自动压缩徽标宽度，防止 980px 窄宽重叠）
            _topBar = new Panel
            {
                Location = new Point(14, 12),
                Size = new Size(1032, 54),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = UiTheme.CardBg
            };
            _topBar.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, _topBar.ClientRectangle, UiTheme.CardBorder, 6);
            _topBar.Resize += (s, e) => { _topBar.Invalidate(); LayoutTopBar(); };

            _lblApp = new Label
            {
                Location = new Point(16, 14),
                Size = new Size(176, 24),
                Font = UiTheme.FontBold(11.5F),
                ForeColor = UiTheme.Primary,
                Text = "🧰 右键菜单工具箱"
            };

            // 顶栏居中紧凑搜索框（适配约 6 字输入，回车直接带关键词跳至统一设置搜索）
            _searchHost = new Panel
            {
                Location = new Point(360, 12),
                Size = new Size(156, 30),
                BackColor = Color.FromArgb(245, 247, 250)
            };
            _searchHost.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, _searchHost.ClientRectangle, UiTheme.CardBorder, 6);

            var lblSearchIcon = new Label
            {
                Location = new Point(7, 5),
                Size = new Size(20, 20),
                Font = UiTheme.FontRegular(8.8F),
                ForeColor = UiTheme.TextSub,
                BackColor = Color.Transparent,
                TextAlign = ContentAlignment.MiddleCenter,
                Cursor = Cursors.Hand,
                Text = "🔍"
            };
            lblSearchIcon.Click += (s, e) => TriggerTopBarSearch();

            _txtTopSearch = new TextBox
            {
                Location = new Point(28, 6),
                Size = new Size(120, 20),
                BorderStyle = BorderStyle.None,
                BackColor = Color.FromArgb(245, 247, 250),
                ForeColor = UiTheme.TextMain,
                Font = UiTheme.FontRegular(9.0F)
            };
            UiTheme.SetPlaceholder(_txtTopSearch, "搜索设置…");
            _txtTopSearch.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    e.Handled = true;
                    TriggerTopBarSearch();
                }
            };
            _searchHost.Controls.AddRange(new Control[] { lblSearchIcon, _txtTopSearch });

            _btnDeviceTransfer = UiTheme.CreateButton("📦 设备直传", 550, 12, 92, 30, UiTheme.TealSoft, UiTheme.Teal, true);
            _btnDeviceTransfer.Click += (s, e) => { using (var f = new LargeFileTransferForm(null, 0)) f.ShowDialog(this); };

            _btnAccountSync = UiTheme.CreateButton("🔑 账号同步", 648, 12, 94, 30, UiTheme.PrimarySoft, UiTheme.Primary, true);
            _btnAccountSync.Click += (s, e) => OpenSettingsAtTab(5);

            _btnCheckUpdate = UiTheme.CreateButton("🔄 检查更新", 748, 12, 90, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnCheckUpdate.Click += (s, e) =>
            {
                _btnCheckUpdate.Enabled = false;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { AutoUpdateEngine.CheckAndShowDialog(this, false); }
                    finally { if (!IsDisposed && IsHandleCreated) UiInvoke(() => _btnCheckUpdate.Enabled = true); }
                });
            };

            _btnStartDaemon = UiTheme.CreateButton("▶ 启动守护", 844, 12, 86, 30, UiTheme.SuccessSoft, UiTheme.Success, true);
            _btnStartDaemon.Visible = false;
            _btnStartDaemon.Click += (s, e) => ThreadPool.QueueUserWorkItem(_ => { DaemonClient.EnsureDaemonStarted(); UiInvoke(PollQueueOnce); });

            _btnSettings = UiTheme.CreateButton("⚙ 统一设置", 930, 12, 90, 30, UiTheme.Primary, Color.White, true);
            _btnSettings.Click += OnOpenSettings;

            _topBar.Controls.AddRange(new Control[] { _lblApp, _searchHost, _btnDeviceTransfer, _btnAccountSync, _btnCheckUpdate, _btnStartDaemon, _btnSettings });
            LayoutTopBar();

            // 主页签容器
            _tabs = new TabControl
            {
                Location = new Point(14, 74),
                Size = new Size(1032, 632),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(9.2F)
            };

            var tabDesignSize = new Size(1024, 602);
            _tabOverview = new TabPage("  🏠 功能总览  ") { BackColor = UiTheme.Bg, Padding = new Padding(6), Size = tabDesignSize };
            _tabQueue    = new TabPage("  📥 双泳道传输队列  ") { BackColor = UiTheme.Bg, Padding = new Padding(6), Size = tabDesignSize };
            _tabCloud    = new TabPage("  ☁ 云端存储管理  ") { BackColor = UiTheme.Bg, Padding = new Padding(6), Size = tabDesignSize };
            _tabHistory  = new TabPage("  🌳 撤销树与历史  ") { BackColor = UiTheme.Bg, Padding = new Padding(6), Size = tabDesignSize };
            _tabTools    = new TabPage("  🔓 解锁与快捷工具  ") { BackColor = UiTheme.Bg, Padding = new Padding(6), Size = tabDesignSize };
            _tabProxyHub = new TabPage("  🌐 代理与资源中心  ") { BackColor = UiTheme.Bg, Padding = new Padding(4), Size = tabDesignSize };

            // 先挂载 TabPage 再构建内部控件，避免 Anchor 基于默认 200x100 尺寸算出负边距导致右侧/底部截断
            _tabs.TabPages.AddRange(new[] { _tabOverview, _tabQueue, _tabCloud, _tabHistory, _tabTools, _tabProxyHub });
            Controls.AddRange(new Control[] { _topBar, _tabs });

            BuildOverviewTab();
            BuildQueueTab();
            BuildCloudTab();
            BuildHistoryTab();
            BuildToolsTab();
            _tabs.SelectedIndexChanged += (s, e) =>
            {
                if (_tabs.SelectedTab == _tabProxyHub) EnsureProxyHubLoaded();
            };
            if (_initialMode == "proxy-hub") EnsureProxyHubLoaded();

            ResumeLayout(false);
            PerformLayout();

            _pollTimer = new System.Windows.Forms.Timer { Interval = 550 };
            _pollTimer.Tick += (s, e) => PollQueueOnce();
        }

        void EnsureProxyHubLoaded()
        {
            if (_proxyHubCtrl != null || _tabProxyHub == null) return;
            _proxyHubCtrl = new ProxyHubControl(() => _cfg);
            _tabProxyHub.Controls.Add(_proxyHubCtrl);
        }

        // =====================================================================
        // Tab 0: 🏠 功能总览与模块开关
        // =====================================================================
        void BuildOverviewTab()
        {
            var topBanner = new Panel
            {
                Location = new Point(8, 8),
                Size = new Size(986, 62),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = UiTheme.CardBg
            };
            topBanner.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, topBanner.ClientRectangle, UiTheme.CardBorder, 6);
            topBanner.Resize += (s, e) => topBanner.Invalidate();

            var lblWelcome = new Label
            {
                Location = new Point(14, 9),
                Size = new Size(680, 22),
                Font = UiTheme.FontBold(10.2F),
                ForeColor = UiTheme.Primary,
                Text = "🧰 右键菜单工具箱 — 功能模块总览（按需开启，未启用模块自动隐藏不打扰）"
            };
            _lblOvHealth = new Label
            {
                Location = new Point(14, 34),
                Size = new Size(730, 20),
                Font = UiTheme.FontRegular(8.4F),
                ForeColor = UiTheme.TextSub,
                Text = "正在检测后台守护与快捷键状态..."
            };

            var btnRefreshOv = UiTheme.CreateButton("🔄 刷新状态", 760, 16, 102, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnRefreshOv.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRefreshOv.Click += (s, e) => { _cfg = AppConfig.LoadUnified(); RefreshModuleSummary(); };

            var btnAllSettings = UiTheme.CreateButton("⚙ 详细设置", 870, 16, 102, 30, UiTheme.Primary, Color.White, true);
            btnAllSettings.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnAllSettings.Click += OnOpenSettings;

            topBanner.Controls.AddRange(new Control[] { lblWelcome, _lblOvHealth, btnRefreshOv, btnAllSettings });

            var grid = new TableLayoutPanel
            {
                Location = new Point(8, 78),
                Size = new Size(986, 496),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                ColumnCount = 2,
                RowCount = 2,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50F));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50F));

            // 卡片 1: FastCopy 本地极速传输
            var c1 = CreateOverviewCard(0, 0, 5, 5);
            var h1 = new Label { Location = new Point(16, 14), Size = new Size(440, 24), Font = UiTheme.FontBold(10.5F), ForeColor = UiTheme.Teal, Text = "⚡ 本地极速传输（FastCopy 磁盘引擎）" };
            _chkOvFastCopy = new CheckBox { Location = new Point(18, 46), Size = new Size(436, 24), Font = UiTheme.FontBold(9F), Text = "开启右键「极速复制到 / 移动到」与历史撤销" };
            _chkOvFastCopy.CheckedChanged += OnOverviewModuleChanged;
            _chkOvLocalFg = new CheckBox { Location = new Point(36, 74), Size = new Size(418, 22), ForeColor = UiTheme.TextMain, Text = "复制 / 移动时弹出独立紧凑进度窗（取消则后台静默）" };
            _chkOvLocalFg.CheckedChanged += OnOverviewModuleChanged;
            _lblOvFastCopyDesc = new Label { Location = new Point(18, 104), Size = new Size(440, 74), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right, Font = UiTheme.FontRegular(8.5F), ForeColor = UiTheme.TextSub };
            var btnOvCopyNow = UiTheme.CreateButton("⚡ 发起极速复制", 18, 190, 122, 32, UiTheme.TealSoft, UiTheme.Teal, true);
            btnOvCopyNow.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            btnOvCopyNow.Click += OnQuickAddLocalCopy;
            _btnOvHistory = UiTheme.CreateButton("↩ 历史与撤销", 148, 190, 110, 32, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnOvHistory.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnOvHistory.Click += (s, e) => { if (_tabs.TabPages.Contains(_tabHistory)) _tabs.SelectedTab = _tabHistory; };
            _btnOvCleanLegacy = UiTheme.CreateButton("🧹 卸载旧版 FastCopy", 266, 190, 162, 32, UiTheme.WarningSoft, UiTheme.Warning, true);
            _btnOvCleanLegacy.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnOvCleanLegacy.Click += OnCleanLegacyFastCopyClick;
            c1.Controls.AddRange(new Control[] { h1, _chkOvFastCopy, _chkOvLocalFg, _lblOvFastCopyDesc, btnOvCopyNow, _btnOvHistory, _btnOvCleanLegacy });

            // 卡片 2: 通用 S3 云端分享
            var c2 = CreateOverviewCard(5, 0, 0, 5);
            var h2 = new Label { Location = new Point(16, 14), Size = new Size(440, 24), Font = UiTheme.FontBold(10.5F), ForeColor = UiTheme.Primary, Text = "☁ 云端对象存储分享（Altare / 甲骨文云 / R2 / S3）" };
            _chkOvCloud = new CheckBox { Location = new Point(18, 46), Size = new Size(436, 24), Font = UiTheme.FontBold(9F), Text = "开启云端右键上传、队列分享与云端文件管理" };
            _chkOvCloud.CheckedChanged += OnOverviewModuleChanged;
            _lblOvCloudDesc = new Label { Location = new Point(18, 78), Size = new Size(440, 100), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right, Font = UiTheme.FontRegular(8.5F), ForeColor = UiTheme.TextSub };
            var btnOvCloudCfg = UiTheme.CreateButton("🔑 配置 / 切换云商", 18, 190, 134, 32, UiTheme.PrimarySoft, UiTheme.Primary, true);
            btnOvCloudCfg.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            btnOvCloudCfg.Click += (s, e) => OpenSettingsAtTab(3);
            _btnOvCloudMgr = UiTheme.CreateButton("☁ 云端管理", 158, 190, 108, 32, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnOvCloudMgr.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnOvCloudMgr.Click += (s, e) => { if (_tabs.TabPages.Contains(_tabCloud)) _tabs.SelectedTab = _tabCloud; };
            var btnOvDevTransfer = UiTheme.CreateButton("📦 设备直传与收件箱", 272, 190, 152, 32, UiTheme.TealSoft, UiTheme.Teal, true);
            btnOvDevTransfer.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            btnOvDevTransfer.Click += (s, e) => { using (var f = new LargeFileTransferForm(null, 0)) f.ShowDialog(this); };
            c2.Controls.AddRange(new Control[] { h2, _chkOvCloud, _lblOvCloudDesc, btnOvCloudCfg, _btnOvCloudMgr, btnOvDevTransfer });

            // 卡片 3: Unlocker 文件解锁
            var c3 = CreateOverviewCard(0, 5, 5, 0);
            var h3 = new Label { Location = new Point(16, 14), Size = new Size(440, 24), Font = UiTheme.FontBold(10.5F), ForeColor = UiTheme.Danger, Text = "🔓 文件占用检测与解锁（Unlocker · 零驱动）" };
            _chkOvUnlocker = new CheckBox { Location = new Point(18, 46), Size = new Size(436, 24), Font = UiTheme.FontBold(9F), Text = "开启右键「一键解除占用 / 解锁粉碎 / 解锁面板」" };
            _chkOvUnlocker.CheckedChanged += OnOverviewModuleChanged;
            _lblOvUnlockerDesc = new Label { Location = new Point(18, 78), Size = new Size(440, 100), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right, Font = UiTheme.FontRegular(8.5F), ForeColor = UiTheme.TextSub };
            var btnOvUnlock = UiTheme.CreateButton("🔓 打开解锁面板", 18, 190, 134, 32, UiTheme.DangerSoft, UiTheme.Danger, true);
            btnOvUnlock.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            btnOvUnlock.Click += (s, e) => { using (var u = new UnlockerForm("")) u.ShowDialog(this); };
            c3.Controls.AddRange(new Control[] { h3, _chkOvUnlocker, _lblOvUnlockerDesc, btnOvUnlock });

            // 卡片 4: ClipGuard 剪贴板守护 & 快捷工具
            var c4 = CreateOverviewCard(5, 5, 0, 0);
            var h4 = new Label { Location = new Point(16, 14), Size = new Size(440, 24), Font = UiTheme.FontBold(10.5F), ForeColor = UiTheme.Success, Text = "🛡 剪贴板监控（UU断环）& 📋 快捷工具" };
            _chkOvClipGuard = new CheckBox { Location = new Point(18, 46), Size = new Size(436, 24), Font = UiTheme.FontBold(9F), Text = "启用 ClipGuard 剪贴板异常监控 + 网易 UU 自动断环" };
            _chkOvClipGuard.CheckedChanged += OnOverviewModuleChanged;
            _chkOvQuickTools = new CheckBox { Location = new Point(18, 74), Size = new Size(436, 22), Font = UiTheme.FontBold(8.8F), Text = "开启「快捷与整理工具」（路径 / 哈希 / 解散 / 归档 / 清单 / AI打包 / 混淆）" };
            _chkOvQuickTools.CheckedChanged += OnOverviewModuleChanged;
            _chkOvTopCopyPath = new CheckBox { Location = new Point(18, 100), Size = new Size(436, 22), ForeColor = UiTheme.Primary, Text = "顶层右键紧邻「右键菜单工具箱」单独显示「复制路径」" };
            _chkOvTopCopyPath.CheckedChanged += OnOverviewModuleChanged;
            _lblOvToolsDesc = new Label { Location = new Point(18, 128), Size = new Size(440, 52), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right, Font = UiTheme.FontRegular(8.5F), ForeColor = UiTheme.TextSub };
            var btnOvProbe = UiTheme.CreateButton("🔍 剪贴板取证", 18, 190, 114, 32, UiTheme.SuccessSoft, UiTheme.Success, true);
            btnOvProbe.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            btnOvProbe.Click += (s, e) => { _tabs.SelectedTab = _tabTools; OnRunClipProbeNow(s, e); };
            var btnOvTopMenu = UiTheme.CreateButton("📌 自定义外置右键", 140, 190, 138, 32, UiTheme.PrimarySoft, UiTheme.Primary, true);
            btnOvTopMenu.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            btnOvTopMenu.Click += (s, e) => OpenSettingsAtTab(1);
            var btnOvHotkeys = UiTheme.CreateButton("⌨ 自定义热键", 286, 190, 116, 32, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnOvHotkeys.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            btnOvHotkeys.Click += (s, e) => OpenSettingsAtTab(2);
            c4.Controls.AddRange(new Control[] { h4, _chkOvClipGuard, _chkOvQuickTools, _chkOvTopCopyPath, _lblOvToolsDesc, btnOvProbe, btnOvTopMenu, btnOvHotkeys });

            grid.Controls.Add(c1, 0, 0);
            grid.Controls.Add(c2, 1, 0);
            grid.Controls.Add(c3, 0, 1);
            grid.Controls.Add(c4, 1, 1);

            _tabOverview.Controls.AddRange(new Control[] { topBanner, grid });
        }

        Panel CreateOverviewCard(int ml, int mt, int mr, int mb)
        {
            var card = new Panel { Size = new Size(480, 238), Dock = DockStyle.Fill, Margin = new Padding(ml, mt, mr, mb), BackColor = UiTheme.CardBg };
            card.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card.ClientRectangle, UiTheme.CardBorder, 6);
            card.Resize += (s, e) => card.Invalidate();
            return card;
        }

        void OnOverviewModuleChanged(object sender, EventArgs e)
        {
            if (_suppressOverviewEvents) return;
            _cfg.Settings.EnableFastCopy = _chkOvFastCopy.Checked;
            _cfg.LocalUseFgWindow = _chkOvLocalFg.Checked;
            _cfg.Settings.EnableAltare = _chkOvCloud.Checked;
            _cfg.Settings.EnableUnlocker = _chkOvUnlocker.Checked;
            _cfg.Settings.EnableQuickTools = _chkOvQuickTools.Checked;
            _cfg.EnableTopCopyPath = _chkOvTopCopyPath.Checked;
            _cfg.Settings.EnableClipGuard = _chkOvClipGuard.Checked;
            _cfg.Settings.ClipGuardInit = true;

            try
            {
                _cfg.SaveAll();
                RegistryMenuManager.ApplyMenus(_cfg.Settings, Application.ExecutablePath);
                if (DaemonClient.IsDaemonRunning())
                    ThreadPool.QueueUserWorkItem(_ => DaemonClient.SendCommand(new DaemonCommand { Action = "reload_config" }, false));
            }
            catch { }

            SyncModuleVisibility();
            _lastQueueFileStamp = null;
            PollQueueOnce();
            RefreshModuleSummary();
            if (_cfg.Settings.EnableAltare && _cfg.HasCloudCredentials() && _cloudItems.Count == 0)
                RefreshCloudListAsync();
        }

        void SyncModuleVisibility()
        {
            var cur = _tabs.SelectedTab;
            var desired = new List<TabPage> { _tabOverview, _tabQueue };
            if (_cfg.Settings.EnableAltare) desired.Add(_tabCloud);
            if (_cfg.Settings.EnableFastCopy) desired.Add(_tabHistory);
            desired.Add(_tabTools);
            desired.Add(_tabProxyHub);

            bool changed = (_tabs.TabPages.Count != desired.Count);
            if (!changed)
            {
                for (int i = 0; i < desired.Count; i++)
                {
                    if (_tabs.TabPages[i] != desired[i]) { changed = true; break; }
                }
            }
            if (changed)
            {
                _tabs.TabPages.Clear();
                _tabs.TabPages.AddRange(desired.ToArray());
                if (cur != null && desired.Contains(cur)) _tabs.SelectedTab = cur;
            }

        }

        // =====================================================================
        // Tab 1: 双泳道传输队列（左：FastCopy 本地泳道 | 右：Altare 云端泳道）
        // =====================================================================
        void BuildQueueTab()
        {
            var lanesRow = new TableLayoutPanel
            {
                Location = new Point(8, 8),
                Size = new Size(966, 92),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            lanesRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            lanesRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            lanesRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

            // 左卡：本地磁盘泳道
            var cardL = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 5, 0), BackColor = UiTheme.CardBg };
            cardL.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, cardL.ClientRectangle, UiTheme.CardBorder, 6);
            cardL.Resize += (s, e) => cardL.Invalidate();
            _lblLocalTitle = new Label { Location = new Point(12, 10), Size = new Size(344, 20), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, Font = UiTheme.FontBold(9.2F), ForeColor = UiTheme.Teal, Text = "⚡ 本地磁盘泳道 (FastCopy)：空闲" };
            _btnPauseLocal = UiTheme.CreateButton("⏸ 暂停", 386, 8, 80, 24, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnPauseLocal.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnPauseLocal.Click += (s, e) => ToggleLane("local");
            _barLocal = new SmoothProgressBar { Location = new Point(12, 40), Size = new Size(454, 12), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, Maximum = 1000 };
            _barLocal.SetColors(Color.FromArgb(45, 212, 191), UiTheme.Teal);
            _lblLocalMetrics = new Label { Location = new Point(12, 60), Size = new Size(454, 18), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, Font = UiTheme.FontRegular(8.2F), ForeColor = UiTheme.TextSub, Text = "支持右键「极速复制到/移动到」及 Alt+C/X/V 热键" };
            cardL.Controls.AddRange(new Control[] { _lblLocalTitle, _btnPauseLocal, _barLocal, _lblLocalMetrics });

            // 右卡：云端上传泳道
            var cardC = new Panel { Dock = DockStyle.Fill, Margin = new Padding(5, 0, 0, 0), BackColor = UiTheme.CardBg };
            cardC.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, cardC.ClientRectangle, UiTheme.CardBorder, 6);
            cardC.Resize += (s, e) => cardC.Invalidate();
            _lblCloudTitle = new Label { Location = new Point(12, 10), Size = new Size(344, 20), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, Font = UiTheme.FontBold(9.2F), ForeColor = UiTheme.Primary, Text = "☁ 云端上传泳道 (Altare)：空闲" };
            _btnPauseCloud = UiTheme.CreateButton("⏸ 暂停", 386, 8, 80, 24, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnPauseCloud.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnPauseCloud.Click += (s, e) => ToggleLane("cloud");
            _barCloud = new SmoothProgressBar { Location = new Point(12, 40), Size = new Size(454, 12), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, Maximum = 1000 };
            _lblCloudMetrics = new Label { Location = new Point(12, 60), Size = new Size(454, 18), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, Font = UiTheme.FontRegular(8.2F), ForeColor = UiTheme.TextSub, Text = "慢速云端上传与本地复制物理隔离，互不阻塞" };
            cardC.Controls.AddRange(new Control[] { _lblCloudTitle, _btnPauseCloud, _barCloud, _lblCloudMetrics });

            lanesRow.Controls.Add(cardL, 0, 0);
            lanesRow.Controls.Add(cardC, 1, 0);

            // 队列过滤与快捷添加条
            var lblF = new Label { Location = new Point(10, 110), Size = new Size(46, 20), ForeColor = UiTheme.TextSub, Text = "泳道:" };
            _cboLaneFilter = new ComboBox { Location = new Point(56, 106), Size = new Size(126, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboLaneFilter.Items.AddRange(new object[] { "全部任务", "仅本地泳道", "仅云端泳道" });
            _cboLaneFilter.SelectedIndex = 0;
            _cboLaneFilter.SelectedIndexChanged += (s, e) => RenderQueueList();

            var btnAddLocal = UiTheme.CreateButton("+ 本地极速复制", 554, 104, 120, 28, UiTheme.TealSoft, UiTheme.Teal, true);
            btnAddLocal.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnAddLocal.Click += OnQuickAddLocalCopy;

            var btnAddCloud = UiTheme.CreateButton("+ 加入云端上传", 682, 104, 120, 28, UiTheme.PrimarySoft, UiTheme.Primary, true);
            btnAddCloud.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnAddCloud.Click += OnQuickAddCloudUpload;

            var btnRetryAll = UiTheme.CreateButton("🔁 重试失败", 810, 104, 82, 28, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnRetryAll.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRetryAll.Click += (s, e) => SendDaemonAsync(new DaemonCommand { Action = "retry", TaskId = "*" });

            _btnQClearDone = UiTheme.CreateButton("🧹 清空", 898, 104, 76, 28, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnQClearDone.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnQClearDone.Click += (s, e) => SendDaemonAsync(new DaemonCommand { Action = "clear_done" });

            _qList = new DoubleBufferedListView
            {
                Location = new Point(8, 140),
                Size = new Size(966, 386),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                HideSelection = false,
                MultiSelect = false,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            _qList.Columns.Add("泳道", 84, HorizontalAlignment.Center);
            _qList.Columns.Add("名称", 250, HorizontalAlignment.Left);
            _qList.Columns.Add("状态", 112, HorizontalAlignment.Center);
            _qList.Columns.Add("速率 / 剩余", 136, HorizontalAlignment.Center);
            _qList.Columns.Add("体积", 82, HorizontalAlignment.Right);
            _qList.Columns.Add("分享链接 / 目标详情", 286, HorizontalAlignment.Left);
            _qList.SelectedIndexChanged += (s, e) => UpdateQueueButtons();
            _qList.DoubleClick += (s, e) => CopyQueueUrl();

            int fy = 536;
            _btnQCopy = UiTheme.CreateButton("📋 复制链接/目标", 8, fy, 134, 34, UiTheme.Primary, Color.White, true);
            _btnQCopy.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnQCopy.Enabled = false;
            _btnQCopy.Click += (s, e) => CopyQueueUrl();

            _btnQOpen = UiTheme.CreateButton("🌐 打开链接/目录", 150, fy, 132, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnQOpen.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnQOpen.Enabled = false;
            _btnQOpen.Click += (s, e) => OpenQueueTarget();

            _btnQRetry = UiTheme.CreateButton("🔁 重试", 290, fy, 84, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnQRetry.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnQRetry.Enabled = false;
            _btnQRetry.Click += (s, e) => { var it = GetSelQueue(); if (it != null) SendDaemonAsync(new DaemonCommand { Action = "retry", TaskId = it.Id }); };

            _btnQCancel = UiTheme.CreateButton("❌ 取消 / 移除", 382, fy, 112, 34, UiTheme.DangerSoft, UiTheme.Danger, false);
            _btnQCancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnQCancel.Enabled = false;
            _btnQCancel.Click += OnQueueCancelRemove;

            _lblQFooter = new Label
            {
                Location = new Point(504, fy + 7),
                Size = new Size(468, 22),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                TextAlign = ContentAlignment.MiddleRight,
                Font = UiTheme.FontRegular(8.4F),
                ForeColor = UiTheme.TextSub,
                Text = "关闭窗口不会中断后台传输，托盘图标持续守护。"
            };

            _tabQueue.Controls.AddRange(new Control[]
            {
                lanesRow, lblF, _cboLaneFilter, btnAddLocal, btnAddCloud, btnRetryAll, _btnQClearDone,
                _qList, _btnQCopy, _btnQOpen, _btnQRetry, _btnQCancel, _lblQFooter
            });
        }

        // =====================================================================
        // Tab 2: Altare 云端管理
        // =====================================================================
        void BuildCloudTab()
        {
            var topCard = new Panel
            {
                Location = new Point(8, 8),
                Size = new Size(966, 98),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = UiTheme.CardBg
            };
            topCard.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, topCard.ClientRectangle, UiTheme.CardBorder, 6);

            _quotaBar = new SmoothProgressBar { Location = new Point(14, 14), Size = new Size(420, 12), Maximum = 1000 };
            _lblQuotaText = new Label { Location = new Point(444, 11), Size = new Size(320, 20), Font = UiTheme.FontRegular(8.4F), ForeColor = UiTheme.TextSub, Text = _cfg.HasCloudCredentials() ? "正在读取云端空间..." : "请先在「⚙ 统一设置」填写云端 S3 密钥" };

            _btnCloudRefresh = UiTheme.CreateButton("🔄 刷新", 778, 8, 82, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnCloudRefresh.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnCloudRefresh.Click += (s, e) => RefreshCloudListAsync();

            _btnCleanParts = UiTheme.CreateButton("🧹 清理残片", 866, 8, 88, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnCleanParts.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnCleanParts.Click += OnCleanMultipartClick;

            var lblUp = new Label { Location = new Point(14, 44), Size = new Size(68, 20), Font = UiTheme.FontBold(8.8F), Text = "上传策略:" };
            _cboDays = new ComboBox { Location = new Point(84, 41), Size = new Size(88, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboDays.Items.AddRange(new object[] { "1 天", "3 天", "7 天", "30 天", "永久保留" });
            _cboDays.SelectedIndex = _cfg.DefaultDays == 0 ? 4 : (_cfg.DefaultDays == 1 ? 0 : (_cfg.DefaultDays == 3 ? 1 : (_cfg.DefaultDays == 30 ? 3 : 2)));

            _chkCompress = new CheckBox { Location = new Point(182, 43), Size = new Size(168, 22), Font = UiTheme.FontBold(8.6F), ForeColor = UiTheme.Purple, Text = "调用 FFmpeg 压缩后上传", Checked = _cfg.FfmpegDefaultEnabled };
            _chkCompress.CheckedChanged += (s, e) => _cboPreset.Enabled = _chkCompress.Checked;

            _cboPreset = new ComboBox { Location = new Point(354, 41), Size = new Size(184, 24), DropDownStyle = ComboBoxStyle.DropDownList, Enabled = _cfg.FfmpegDefaultEnabled };
            int ps = 0;
            for (int i = 0; i < FfmpegCompressor.Presets.Length; i++)
            {
                _cboPreset.Items.Add(FfmpegCompressor.Presets[i].Name);
                if (string.Equals(FfmpegCompressor.Presets[i].Id, _cfg.FfmpegPreset, StringComparison.OrdinalIgnoreCase)) ps = i;
            }
            _cboPreset.SelectedIndex = ps;

            var btnBgUp = UiTheme.CreateButton("⬇ 加入云端后台队列", 674, 40, 140, 28, UiTheme.PrimarySoft, UiTheme.Primary, true);
            btnBgUp.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnBgUp.Click += OnQuickAddCloudUpload;

            var btnFgUp = UiTheme.CreateButton("+ 前台窗口上传", 822, 40, 132, 28, UiTheme.Primary, Color.White, true);
            btnFgUp.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnFgUp.Click += OnPickForegroundUpload;

            var lblTip = new Label { Location = new Point(14, 72), Size = new Size(938, 18), Font = UiTheme.FontRegular(8.1F), ForeColor = UiTheme.TextSub, Text = "双击任意文件一键生成/续签分享链接并复制 · 支持直接把视频文件拖进本窗口上传" };
            topCard.Controls.AddRange(new Control[] { _quotaBar, _lblQuotaText, _btnCloudRefresh, _btnCleanParts, lblUp, _cboDays, _chkCompress, _cboPreset, btnBgUp, btnFgUp, lblTip });

            var lblS = new Label { Location = new Point(10, 118), Size = new Size(44, 20), ForeColor = UiTheme.TextSub, Text = "筛选:" };
            _txtSearch = new TextBox { Location = new Point(56, 114), Size = new Size(216, 24) };
            UiTheme.SetPlaceholder(_txtSearch, "输入文件名或 Key 关键词筛选...");
            _txtSearch.TextChanged += (s, e) => RenderCloudList();
            _cboFilterDays = new ComboBox { Location = new Point(280, 114), Size = new Size(124, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboFilterDays.Items.AddRange(new object[] { "全部策略", "保留 1 天", "保留 3 天", "保留 7 天", "保留 30 天", "长期保留 (keep/)" });
            _cboFilterDays.SelectedIndex = 0;
            _cboFilterDays.SelectedIndexChanged += (s, e) => RenderCloudList();

            var lblCurPro = new Label { Location = new Point(418, 118), Size = new Size(68, 20), ForeColor = UiTheme.Primary, Font = UiTheme.FontBold(8.5F), Text = "云端服务:" };
            _cboCloudProvider = new ComboBox
            {
                Location = new Point(488, 114),
                Size = new Size(374, 24),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            _cboCloudProvider.SelectedIndexChanged += OnCloudProviderQuickSwitch;

            var btnCfgCloud = UiTheme.CreateButton("⚙ 配置云商", 870, 113, 102, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnCfgCloud.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnCfgCloud.Click += (s, e) => OpenSettingsAtTab(3);

            PopulateCloudProviderCombo();

            _cloudList = new DoubleBufferedListView
            {
                Location = new Point(8, 144),
                Size = new Size(966, 382),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                HideSelection = false,
                MultiSelect = true,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            _cloudList.Columns.Add("文件名", 316, HorizontalAlignment.Left);
            _cloudList.Columns.Add("大小", 90, HorizontalAlignment.Right);
            _cloudList.Columns.Add("策略", 66, HorizontalAlignment.Center);
            _cloudList.Columns.Add("上传时间", 136, HorizontalAlignment.Center);
            _cloudList.Columns.Add("预计剩余", 112, HorizontalAlignment.Center);
            _cloudList.Columns.Add("云端 Key", 224, HorizontalAlignment.Left);
            _cloudList.SelectedIndexChanged += (s, e) => UpdateCloudButtons();
            _cloudList.DoubleClick += (s, e) => CopyCloudLinksAsync();
            _cloudList.ColumnClick += (s, e) => { if (_cloudSortCol == e.Column) _cloudSortAsc = !_cloudSortAsc; else { _cloudSortCol = e.Column; _cloudSortAsc = (e.Column == 0); } RenderCloudList(); };

            int fy = 536;
            _btnCloudCopy = UiTheme.CreateButton("📋 复制 / 续签链接", 8, fy, 146, 34, UiTheme.Primary, Color.White, true);
            _btnCloudCopy.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnCloudCopy.Enabled = false;
            _btnCloudCopy.Click += (s, e) => CopyCloudLinksAsync();

            _btnCloudOpen = UiTheme.CreateButton("🌐 浏览器播放", 162, fy, 114, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnCloudOpen.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnCloudOpen.Enabled = false;
            _btnCloudOpen.Click += (s, e) => OpenCloudInBrowserAsync();

            _btnCloudDetail = UiTheme.CreateButton("ℹ 详情", 284, fy, 76, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnCloudDetail.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnCloudDetail.Enabled = false;
            _btnCloudDetail.Click += (s, e) => ShowCloudDetailAsync();

            _btnCloudDelete = UiTheme.CreateButton("🗑 立即删除", 368, fy, 102, 34, UiTheme.DangerSoft, UiTheme.Danger, false);
            _btnCloudDelete.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnCloudDelete.Enabled = false;
            _btnCloudDelete.Click += (s, e) => DeleteCloudSelected();

            _lblCloudFooter = new Label { Location = new Point(480, fy + 7), Size = new Size(492, 22), Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right, TextAlign = ContentAlignment.MiddleRight, Font = UiTheme.FontRegular(8.4F), ForeColor = UiTheme.TextSub, Text = "就绪" };

            _tabCloud.Controls.AddRange(new Control[]
            {
                topCard, lblS, _txtSearch, _cboFilterDays, lblCurPro, _cboCloudProvider, btnCfgCloud, _cloudList,
                _btnCloudCopy, _btnCloudOpen, _btnCloudDetail, _btnCloudDelete, _lblCloudFooter
            });
        }

        void PopulateCloudProviderCombo()
        {
            if (_cboCloudProvider == null) return;
            _suppressCloudProviderSwitch = true;
            _cboCloudProvider.Items.Clear();
            _cloudProviderIds.Clear();

            string activeId = (_cfg.CloudProvider ?? "altare").ToLowerInvariant();
            int selIdx = 0;

            foreach (var preset in CloudProviders.Presets)
            {
                string pid = preset.Id.ToLowerInvariant();
                CloudProviderProfile prof = null;
                bool hasProf = _cfg.ProviderProfiles != null && _cfg.ProviderProfiles.TryGetValue(pid, out prof)
                    && prof != null && !string.IsNullOrEmpty(prof.Bucket) && !string.IsNullOrEmpty(prof.AccessKey);

                bool isActive = string.Equals(pid, activeId, StringComparison.OrdinalIgnoreCase);
                string shortName = AppConfig.GetProviderDisplayShort(pid);
                string label;
                if (hasProf)
                    label = string.Format("● {0} · {1}", shortName, prof.Bucket);
                else if (isActive && _cfg.HasCloudCredentials())
                    label = string.Format("● {0} · {1}", shortName, _cfg.Bucket);
                else
                    label = string.Format("○ {0}（未配置）", shortName);

                int idx = _cboCloudProvider.Items.Add(label);
                _cloudProviderIds.Add(pid);
                if (isActive) selIdx = idx;
            }

            if (_cboCloudProvider.Items.Count > 0) _cboCloudProvider.SelectedIndex = selIdx;
            _suppressCloudProviderSwitch = false;
        }

        void OnCloudProviderQuickSwitch(object sender, EventArgs e)
        {
            if (_suppressCloudProviderSwitch) return;
            int idx = _cboCloudProvider.SelectedIndex;
            if (idx < 0 || idx >= _cloudProviderIds.Count) return;

            string pid = _cloudProviderIds[idx];
            if (string.Equals(pid, _cfg.CloudProvider, StringComparison.OrdinalIgnoreCase)) return;

            bool hasCreds = _cfg.SwitchToProvider(pid);
            _cfg.SaveAll();
            if (DaemonClient.IsDaemonRunning())
                DaemonClient.SendCommand(new DaemonCommand { Action = "reload_config" }, false);

            // 同步更新顶部徽章、默认保留天数、功能总览与当前列表
            _cboDays.SelectedIndex = _cfg.DefaultDays == 0 ? 4 : (_cfg.DefaultDays == 1 ? 0 : (_cfg.DefaultDays == 3 ? 1 : (_cfg.DefaultDays == 30 ? 3 : 2)));
            PopulateCloudProviderCombo();
            SyncModuleVisibility();
            RefreshModuleSummary();

            _cloudItems.Clear();
            RenderCloudList();
            if (hasCreds && _cfg.HasCloudCredentials())
            {
                RefreshCloudListAsync();
            }
            else
            {
                _quotaBar.Value = 0;
                _lblQuotaText.Text = string.Format("尚未配置 {0} 密钥，点击右侧「⚙ 配置云商」填写", _cfg.ProviderShortName);
                _lblCloudFooter.Text = _cfg.ProviderShortName + " 未配置";
            }
        }

        // =====================================================================
        // Tab 3: SQLite 撤销树与本地操作历史
        // =====================================================================
        void BuildHistoryTab()
        {
            var topCard = new Panel
            {
                Location = new Point(8, 8),
                Size = new Size(966, 68),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = UiTheme.CardBg
            };
            topCard.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, topCard.ClientRectangle, UiTheme.CardBorder, 6);

            var lblH = new Label
            {
                Location = new Point(14, 10),
                Size = new Size(560, 22),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontBold(10F),
                ForeColor = UiTheme.Teal,
                Text = "🌳 SQLite 持久化撤销树 (Undo Tree) — 分支安全回滚与任意节点跳转"
            };
            _lblUndoPointer = new Label
            {
                Location = new Point(14, 36),
                Size = new Size(560, 20),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.4F),
                ForeColor = UiTheme.TextSub,
                Text = "正在读取本地撤销树与 Vault 保险箱状态..."
            };

            _btnUndoNode = UiTheme.CreateButton("↩ 撤销", 588, 17, 86, 34, UiTheme.WarningSoft, UiTheme.Warning, true);
            _btnUndoNode.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnUndoNode.Click += OnUndoLastLocalClick;

            _btnRedoNode = UiTheme.CreateButton("↪ 重做", 682, 17, 86, 34, UiTheme.PrimarySoft, UiTheme.Primary, true);
            _btnRedoNode.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnRedoNode.Click += OnRedoNextLocalClick;

            _btnJumpNode = UiTheme.CreateButton("🎯 跳转到选中", 776, 17, 104, 34, UiTheme.TealSoft, UiTheme.Teal, true);
            _btnJumpNode.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnJumpNode.Enabled = false;
            _btnJumpNode.Click += OnJumpSelectedNodeClick;

            _btnVaultClean = UiTheme.CreateButton("🧹 Vault", 888, 17, 68, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnVaultClean.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnVaultClean.Click += (s, e) => { using (var d = new VaultCleanupDialog()) { d.ShowDialog(this); if (d.Cleaned) RefreshLocalHistoryAsync(); } };

            topCard.Controls.AddRange(new Control[] { lblH, _lblUndoPointer, _btnUndoNode, _btnRedoNode, _btnJumpNode, _btnVaultClean });

            var lblF = new Label { Location = new Point(8, 88), Size = new Size(44, 22), Font = UiTheme.FontRegular(9F), Text = "筛选：" };
            _txtUndoSearch = new TextBox { Location = new Point(52, 84), Size = new Size(256, 24) };
            UiTheme.SetPlaceholder(_txtUndoSearch, "搜索操作摘要、目标目录或分枝...");
            _undoSearchDebounce = new System.Windows.Forms.Timer { Interval = 260 };
            _undoSearchDebounce.Tick += (s, e) => { _undoSearchDebounce.Stop(); RefreshLocalHistoryAsync(); };
            _txtUndoSearch.TextChanged += (s, e) => { _undoSearchDebounce.Stop(); _undoSearchDebounce.Start(); };

            _cboUndoFilter = new ComboBox { Location = new Point(316, 84), Size = new Size(154, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboUndoFilter.Items.AddRange(new object[] { "全部状态", "仅已生效 (applied)", "仅已撤销 (undone)", "冲突 / 异常状态" });
            _cboUndoFilter.SelectedIndex = 0;
            _cboUndoFilter.SelectedIndexChanged += (s, e) => RefreshLocalHistoryAsync();

            var btnLegacyHist = UiTheme.CreateButton("📜 旧引擎日志", 584, 83, 100, 28, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnLegacyHist.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnLegacyHist.Click += OnViewLegacyEngineHistClick;

            var btnRefreshH = UiTheme.CreateButton("🔄 刷新", 692, 83, 78, 28, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnRefreshH.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRefreshH.Click += (s, e) => RefreshLocalHistoryAsync();

            _btnUndoDetail = UiTheme.CreateButton("🔍 详情与子项", 778, 83, 104, 28, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnUndoDetail.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnUndoDetail.Enabled = false;
            _btnUndoDetail.Click += (s, e) => OpenSelectedUndoDetail();

            var btnCopyNow = UiTheme.CreateButton("⚡ 复制...", 890, 83, 84, 28, UiTheme.Primary, Color.White, true);
            btnCopyNow.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnCopyNow.Click += OnQuickAddLocalCopy;

            _undoList = new DoubleBufferedListView
            {
                Location = new Point(8, 118),
                Size = new Size(966, 416),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                HideSelection = false,
                MultiSelect = false,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            _undoList.Columns.Add("位置", 50, HorizontalAlignment.Center);
            _undoList.Columns.Add("操作树 / 分支时间线", 322, HorizontalAlignment.Left);
            _undoList.Columns.Add("类型", 74, HorizontalAlignment.Center);
            _undoList.Columns.Add("状态", 94, HorizontalAlignment.Center);
            _undoList.Columns.Add("项目 / 体积", 116, HorizontalAlignment.Right);
            _undoList.Columns.Add("目标 / 路径摘要", 196, HorizontalAlignment.Left);
            _undoList.Columns.Add("时间", 104, HorizontalAlignment.Center);
            _undoList.SelectedIndexChanged += (s, e) => UpdateUndoButtons();
            _undoList.DoubleClick += (s, e) => OpenSelectedUndoDetail();

            var undoMenu = new ContextMenuStrip();
            undoMenu.Items.Add("🎯 跳转到此节点", null, (s, e) => OnJumpSelectedNodeClick(s, e));
            undoMenu.Items.Add("🔍 查看文件子项与审计日志", null, (s, e) => OpenSelectedUndoDetail());
            undoMenu.Items.Add("📋 复制目标路径", null, (s, e) =>
            {
                var n = GetSelUndoNode();
                if (n != null && !string.IsNullOrEmpty(n.TargetSummary) && UiTheme.CopyTextSafe(n.TargetSummary))
                    _lblHistStatus.Text = "✔ 已复制目标路径：" + n.TargetSummary;
            });
            _undoList.ContextMenuStrip = undoMenu;

            _lblHistStatus = new Label
            {
                Location = new Point(10, 544),
                Size = new Size(962, 22),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.4F),
                ForeColor = UiTheme.TextSub,
                Text = "就绪"
            };

            _tabHistory.Controls.AddRange(new Control[]
            {
                topCard, lblF, _txtUndoSearch, _cboUndoFilter,
                btnLegacyHist, btnRefreshH, _btnUndoDetail, btnCopyNow,
                _undoList, _lblHistStatus
            });
        }

        // =====================================================================
        // Tab 4: 🔓 文件解锁 (Unlocker) 与快捷工具
        // =====================================================================
        void BuildToolsTab()
        {
            var cardUnlock = new Panel
            {
                Location = new Point(8, 8),
                Size = new Size(966, 142),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = UiTheme.CardBg
            };
            cardUnlock.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, cardUnlock.ClientRectangle, UiTheme.CardBorder, 6);

            var lblUH = new Label { Location = new Point(16, 12), Size = new Size(600, 24), Font = UiTheme.FontBold(10.5F), ForeColor = UiTheme.Danger, Text = "🔓 文件 / 文件夹占用解锁 (Unlocker)" };
            var lblUS = new Label { Location = new Point(16, 38), Size = new Size(930, 20), Font = UiTheme.FontRegular(8.4F), ForeColor = UiTheme.TextSub, Text = "删不掉文件或提示「正在被另一程序使用」？拖入或选择路径，立即揪出占用进程并一键解锁、移入回收站或重命名。" };

            _txtToolTarget = new TextBox { Location = new Point(16, 68), Size = new Size(600, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            UiTheme.SetPlaceholder(_txtToolTarget, "拖入被占用的文件/文件夹，或点击右侧浏览选择...");
            var btnPickF = UiTheme.CreateButton("选文件", 624, 67, 68, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnPickF.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnPickF.Click += (s, e) => { using (var ofd = new OpenFileDialog()) if (ofd.ShowDialog(this) == DialogResult.OK) _txtToolTarget.Text = ofd.FileName; };

            var btnPickD = UiTheme.CreateButton("选文件夹", 698, 67, 76, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnPickD.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnPickD.Click += (s, e) => { string d = FolderPicker.PickFolder("选择文件夹"); if (!string.IsNullOrEmpty(d)) _txtToolTarget.Text = d; };

            var btnOpenUnlocker = UiTheme.CreateButton("🔓 打开解锁面板", 782, 65, 168, 30, UiTheme.Danger, Color.White, true);
            btnOpenUnlocker.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnOpenUnlocker.Click += (s, e) => { using (var u = new UnlockerForm(_txtToolTarget.Text.Trim())) u.ShowDialog(this); };

            var btnHashNow = UiTheme.CreateButton("🔑 计算上方文件 MD5 + SHA256", 16, 102, 224, 28, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnHashNow.Click += OnComputeHashNowClick;

            var btnCopyPathNow = UiTheme.CreateButton("📋 复制路径", 248, 102, 102, 28, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnCopyPathNow.Click += (s, e) => { if (UiTheme.CopyTextSafe(_txtToolTarget.Text.Trim())) btnCopyPathNow.Text = "✔ 已复制"; };

            var btnSplitTransfer = UiTheme.CreateButton("📦 设备直传（发送 / 切片）", 360, 102, 184, 28, UiTheme.PrimarySoft, UiTheme.Primary, true);
            btnSplitTransfer.Click += (s, e) =>
            {
                string t = (_txtToolTarget.Text ?? "").Trim().Trim('"');
                using (var f = new LargeFileTransferForm(File.Exists(t) ? t : null, 0)) f.ShowDialog(this);
            };

            var btnRecvTransfer = UiTheme.CreateButton("📥 云端收件箱", 552, 102, 126, 28, UiTheme.SuccessSoft, UiTheme.Success, true);
            btnRecvTransfer.Click += (s, e) =>
            {
                string t = (_txtToolTarget.Text ?? "").Trim().Trim('"');
                using (var f = new LargeFileTransferForm(File.Exists(t) ? t : null, 1)) f.ShowDialog(this);
            };

            cardUnlock.Controls.AddRange(new Control[] { lblUH, lblUS, _txtToolTarget, btnPickF, btnPickD, btnOpenUnlocker, btnHashNow, btnCopyPathNow, btnSplitTransfer, btnRecvTransfer });

            // 批量整理与专项实用工具快捷卡（合入 DIY右键菜单 6 大实用工具）
            var cardBatch = new Panel
            {
                Location = new Point(8, 156),
                Size = new Size(966, 76),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = UiTheme.CardBg
            };
            cardBatch.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, cardBatch.ClientRectangle, UiTheme.CardBorder, 6);
            var lblBH = new Label { Location = new Point(16, 10), Size = new Size(760, 20), Font = UiTheme.FontBold(9.5F), ForeColor = UiTheme.Primary, Text = "🧰 批量整理与专项工具箱（可直接点击或从文件夹右键启动；解散 / 归档 / 筛最新全程接入 SQLite 撤销树）" };
            Func<string> getTargetDirOrEmpty = () =>
            {
                string t = (_txtToolTarget.Text ?? "").Trim().Trim('"');
                if (Directory.Exists(t)) return t;
                if (File.Exists(t)) return Path.GetDirectoryName(t) ?? "";
                return "";
            };
            var bDissolve = UiTheme.CreateButton("📂 批量解散文件夹", 16, 36, 148, 28, UiTheme.TealSoft, UiTheme.Teal, true);
            bDissolve.Click += (s, e) => { string d = getTargetDirOrEmpty(); using (var f = new DissolveFoldersForm(string.IsNullOrEmpty(d) ? null : new[] { d })) f.ShowDialog(this); RefreshLocalHistoryAsync(); };
            var bClassify = UiTheme.CreateButton("🗂 文件夹归档整理", 172, 36, 148, 28, UiTheme.PrimarySoft, UiTheme.Primary, true);
            bClassify.Click += (s, e) => { using (var f = new ClassifyFilesForm(getTargetDirOrEmpty())) f.ShowDialog(this); RefreshLocalHistoryAsync(); };
            var bLatest = UiTheme.CreateButton("🕒 筛选最新文件", 328, 36, 138, 28, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            bLatest.Click += (s, e) => { using (var f = new LatestFilesForm(getTargetDirOrEmpty())) f.ShowDialog(this); RefreshLocalHistoryAsync(); };
            var bDirList = UiTheme.CreateButton("📊 生成目录清单", 474, 36, 138, 28, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            bDirList.Click += (s, e) => { using (var f = new DirListToolForm(getTargetDirOrEmpty())) f.ShowDialog(this); };
            var bAiPack = UiTheme.CreateButton("📦 项目 AI 打包", 620, 36, 138, 28, UiTheme.PurpleSoft, UiTheme.Purple, true);
            bAiPack.Click += (s, e) => { using (var f = new AiPackerToolForm(getTargetDirOrEmpty())) f.ShowDialog(this); };
            var bImgObf = UiTheme.CreateButton("🖼 图片混淆处理", 766, 36, 148, 28, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            bImgObf.Click += (s, e) =>
            {
                string t = (_txtToolTarget.Text ?? "").Trim().Trim('"');
                using (var f = new ImageObfuscatorForm(string.IsNullOrEmpty(t) ? null : new[] { t })) f.ShowDialog(this);
            };
            cardBatch.Controls.AddRange(new Control[] { lblBH, bDissolve, bClassify, bLatest, bDirList, bAiPack, bImgObf });

            // 剪贴板守护 + 日志快捷卡片（迁回 Fastcopy 完整监控与 UU 自动断环）
            var cardCg = new Panel
            {
                Location = new Point(8, 240),
                Size = new Size(966, 94),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = UiTheme.CardBg
            };
            cardCg.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, cardCg.ClientRectangle, UiTheme.CardBorder, 6);

            var lblCgH = new Label { Location = new Point(16, 12), Size = new Size(520, 22), Font = UiTheme.FontBold(10F), ForeColor = UiTheme.Success, Text = "🛡 剪贴板异常监控 + 网易 UU 远程回环自动断环 (ClipGuard)" };
            _lblClipGuardState = new Label { Location = new Point(16, 38), Size = new Size(640, 20), Font = UiTheme.FontRegular(8.4F), ForeColor = UiTheme.TextSub, Text = "检测状态中..." };

            _btnToggleClipGuard = UiTheme.CreateButton("切换守护", 844, 10, 106, 28, UiTheme.SuccessSoft, UiTheme.Success, true);
            _btnToggleClipGuard.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnToggleClipGuard.Click += (s, e) =>
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    DaemonClient.SendCommand(new DaemonCommand { Action = "toggle_clipguard" }, true);
                    Thread.Sleep(300);
                    UiInvoke(() => { _cfg = AppConfig.LoadUnified(); RefreshModuleSummary(); });
                });
            };

            var btnViewCgLog = UiTheme.CreateButton("📄 剪贴板/断环日志", 16, 62, 146, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnViewCgLog.Click += (s, e) => OpenLogInNotepad(AppPaths.ClipGuardLogPath);

            var btnViewEngLog = UiTheme.CreateButton("📄 复制引擎日志", 170, 62, 124, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnViewEngLog.Click += (s, e) => OpenLogInNotepad(AppPaths.FastCopyEngineLogPath);

            var btnViewLogDir = UiTheme.CreateButton("📂 打开全部日志目录", 302, 62, 148, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnViewLogDir.Click += (s, e) => { try { Directory.CreateDirectory(AppPaths.LogDir); System.Diagnostics.Process.Start("explorer.exe", AppPaths.LogDir); } catch { } };

            var btnClipProbe = UiTheme.CreateButton("🔍 立即剪贴板取证快照", 458, 62, 158, 26, UiTheme.PrimarySoft, UiTheme.Primary, true);
            btnClipProbe.Click += OnRunClipProbeNow;

            var btnEditHotkeys = UiTheme.CreateButton("⌨ 自定义全局快捷键", 802, 62, 148, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnEditHotkeys.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnEditHotkeys.Click += (s, e) => OpenSettingsAtTab(2);

            cardCg.Controls.AddRange(new Control[] { lblCgH, _lblClipGuardState, _btnToggleClipGuard, btnViewCgLog, btnViewEngLog, btnViewLogDir, btnClipProbe, btnEditHotkeys });

            // 校验/快照结果框
            _txtHashResult = new TextBox
            {
                Location = new Point(8, 342),
                Size = new Size(966, 88),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Consolas", 9F),
                Text = "在此可查看文件 MD5 / SHA256 校验结果或 ClipProbe 剪贴板快照。"
            };

            // 模块概览卡
            var cardMod = new Panel
            {
                Location = new Point(8, 438),
                Size = new Size(966, 130),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = UiTheme.CardBg
            };
            cardMod.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, cardMod.ClientRectangle, UiTheme.CardBorder, 6);

            var lblMH = new Label { Location = new Point(16, 12), Size = new Size(460, 22), Font = UiTheme.FontBold(10F), ForeColor = UiTheme.Primary, Text = "🧩 当前右键工具箱模块、热键与配置摘要" };
            var btnCfg = UiTheme.CreateButton("⚙ 管理模块与设置", 796, 10, 154, 28, UiTheme.PrimarySoft, UiTheme.Primary, true);
            btnCfg.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnCfg.Click += OnOpenSettings;

            _lblModuleSummary = new Label
            {
                Location = new Point(16, 42),
                Size = new Size(934, 114),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.8F),
                ForeColor = UiTheme.TextMain
            };

            cardMod.Controls.AddRange(new Control[] { lblMH, btnCfg, _lblModuleSummary });
            _tabTools.Controls.AddRange(new Control[] { cardUnlock, cardBatch, cardCg, _txtHashResult, cardMod });
        }

        // =====================================================================
        // 双泳道队列刷新与操作
        // =====================================================================
        void PollQueueOnce()
        {
            bool running = DaemonClient.IsDaemonRunning();
            if (!_lastDaemonRunning.HasValue || _lastDaemonRunning.Value != running)
            {
                _lastDaemonRunning = running;
                _btnStartDaemon.Visible = !running;
                LayoutTopBar();
            }

            string stamp = GetQueueFileStamp();
            if (_lastQueue != null && stamp == _lastQueueFileStamp) return;
            _lastQueueFileStamp = stamp;

            var qf = TransferQueueStore.Load();
            _lastQueue = qf;

            TransferTaskItem activeL = null, activeC = null;
            int liveL = 0, liveC = 0;
            foreach (var it in qf.Items)
            {
                bool live = (it.Status == "pending" || it.Status == "running" || it.Status == "compressing" || it.Status == "uploading");
                if (!live) continue;
                if (it.Lane == "local") { liveL++; if (it.Status == "running") activeL = it; }
                else { liveC++; if (it.Status == "compressing" || it.Status == "uploading") activeC = it; }
            }

            if (_wasCloudRunning && activeC == null && _cfg.HasCloudCredentials()) RefreshCloudListAsync();
            if (_wasLocalRunning && activeL == null && _cfg.Settings.EnableFastCopy) RefreshLocalHistoryAsync();
            _wasCloudRunning = (activeC != null);
            _wasLocalRunning = (activeL != null);

            int liveAll = liveL + liveC;
            string tabTitle = liveAll > 0 ? string.Format("  📥 双泳道传输队列 ({0})  ", liveAll) : "  📥 双泳道传输队列  ";
            if (_tabQueue.Text != tabTitle) _tabQueue.Text = tabTitle;

            string pauseL = qf.LocalPaused ? "▶ 继续" : "⏸ 暂停";
            string pauseC = qf.CloudPaused ? "▶ 继续" : "⏸ 暂停";
            if (_btnPauseLocal.Text != pauseL) _btnPauseLocal.Text = pauseL;
            if (_btnPauseCloud.Text != pauseC) _btnPauseCloud.Text = pauseC;

            if (activeL != null)
            {
                _lblLocalTitle.Text = "⚡ 本地泳道：" + FormatUtil.Ellipsis(activeL.DisplayName, 30);
                _barLocal.Value = (int)Math.Min(1000, Math.Max(0, activeL.Progress * 1000));
                _lblLocalMetrics.Text = string.Format("{0:P1} · {1} · 剩余 {2}", activeL.Progress, activeL.SpeedText ?? "--", activeL.EtaText ?? "--");
            }
            else
            {
                _lblLocalTitle.Text = qf.LocalPaused ? "⚡ 本地磁盘泳道：已暂停" : "⚡ 本地磁盘泳道 (FastCopy)：空闲";
                _barLocal.Value = 0;
                _lblLocalMetrics.Text = liveL > 0 ? string.Format("队列中有 {0} 项等待", liveL) : "支持右键极速复制/移动 及 Alt+C/X/V 热键";
            }

            if (activeC != null)
            {
                string st = activeC.Status == "compressing" ? "🎬 压缩：" : "☁ 上传：";
                _lblCloudTitle.Text = st + FormatUtil.Ellipsis(activeC.DisplayName, 30);
                _barCloud.SetColors(activeC.Status == "compressing" ? Color.FromArgb(148, 102, 232) : Color.FromArgb(51, 153, 255),
                    activeC.Status == "compressing" ? UiTheme.Purple : UiTheme.Primary);
                _barCloud.Value = (int)Math.Min(1000, Math.Max(0, activeC.Progress * 1000));
                _lblCloudMetrics.Text = string.Format("{0:P1} · {1} · 剩余 {2}", activeC.Progress, activeC.SpeedText ?? "--", activeC.EtaText ?? "--");
            }
            else
            {
                _lblCloudTitle.Text = !_cfg.Settings.EnableAltare
                    ? "☁ 云端上传泳道：模块已关闭"
                    : (qf.CloudPaused ? "☁ 云端上传泳道：已暂停" : string.Format("☁ 云端上传泳道 ({0})：空闲", _cfg.ProviderShortName));
                _barCloud.Value = 0;
                _lblCloudMetrics.Text = !_cfg.Settings.EnableAltare
                    ? "可在「🏠 功能总览」随时开启（支持 Altare / 甲骨文云 / R2 / S3）"
                    : (liveC > 0 ? string.Format("队列中有 {0} 项等待", liveC) : "慢速云端上传与本地复制物理隔离，互不阻塞");
            }

            RenderQueueList();
        }

        static string GetQueueFileStamp()
        {
            try
            {
                var fi = new FileInfo(AppPaths.QueuePath);
                if (!fi.Exists) return "missing";
                return fi.LastWriteTimeUtc.Ticks.ToString() + ":" + fi.Length.ToString();
            }
            catch { return DateTime.UtcNow.Ticks.ToString(); }
        }

        void RenderQueueList()
        {
            if (_lastQueue == null) return;
            int filterIdx = _cboLaneFilter.SelectedIndex; // 0=all, 1=local, 2=cloud

            var visible = new List<TransferTaskItem>();
            for (int i = _lastQueue.Items.Count - 1; i >= 0; i--)
            {
                var it = _lastQueue.Items[i];
                if (filterIdx == 1 && it.Lane != "local") continue;
                if (filterIdx == 2 && it.Lane != "cloud") continue;
                visible.Add(it);
            }

            bool sameShape = (_lastRenderedFilter == filterIdx && _qList.Items.Count == visible.Count);
            if (sameShape)
            {
                for (int i = 0; i < visible.Count; i++)
                {
                    var cur = _qList.Items[i].Tag as TransferTaskItem;
                    if (cur == null || cur.Id != visible[i].Id) { sameShape = false; break; }
                }
            }

            if (sameShape)
            {
                for (int i = 0; i < visible.Count; i++)
                    UpdateQueueListRow(_qList.Items[i], visible[i]);
                UpdateQueueButtons();
                return;
            }

            _lastRenderedFilter = filterIdx;
            string selId = null;
            if (_qList.SelectedItems.Count > 0)
            {
                var cur = _qList.SelectedItems[0].Tag as TransferTaskItem;
                if (cur != null) selId = cur.Id;
            }

            _qList.BeginUpdate();
            _qList.Items.Clear();
            foreach (var it in visible)
            {
                var lvi = new ListViewItem("");
                for (int c = 0; c < 5; c++) lvi.SubItems.Add("");
                UpdateQueueListRow(lvi, it);
                if (selId != null && it.Id == selId) lvi.Selected = true;
                _qList.Items.Add(lvi);
            }
            _qList.EndUpdate();
            UpdateQueueButtons();
        }

        static void UpdateQueueListRow(ListViewItem lvi, TransferTaskItem it)
        {
            string laneTag = it.Lane == "local"
                ? (it.Kind == "move" ? "⚡ 本地移动" : "⚡ 本地复制")
                : (it.Compress ? "☁ 压缩上传" : "☁ 云端上传");

            string stText;
            Color fg = UiTheme.TextMain;
            switch (it.Status)
            {
                case "running":     stText = string.Format("⚡ {0:P0}", it.Progress); fg = UiTheme.Teal; break;
                case "compressing": stText = string.Format("🎬 压缩 {0:P0}", it.Progress); fg = UiTheme.Purple; break;
                case "uploading":   stText = string.Format("☁ 上传 {0:P0}", it.Progress); fg = UiTheme.Primary; break;
                case "pending":     stText = "⏳ 排队中"; fg = UiTheme.TextSub; break;
                case "completed":   stText = "✔ 已完成"; fg = UiTheme.Success; break;
                case "failed":      stText = "❌ 失败"; fg = UiTheme.Danger; break;
                default:            stText = "已取消"; fg = UiTheme.TextSub; break;
            }

            string sp = (it.Status == "running" || it.Status == "compressing" || it.Status == "uploading")
                ? string.Format("{0} / {1}", it.SpeedText ?? "--", it.EtaText ?? "--")
                : (it.Status == "completed" ? (it.SpeedText ?? "完成") : "--");

            string name = it.DisplayName ?? "";
            string sizeText = it.TotalSize > 0 ? FormatUtil.FormatBytes(it.TotalSize) : "--";
            string detail = !string.IsNullOrEmpty(it.ShareUrl) ? it.ShareUrl : (it.DetailText ?? "");

            lvi.Tag = it;
            if (lvi.ForeColor != fg) lvi.ForeColor = fg;
            if (lvi.Text != laneTag) lvi.Text = laneTag;
            if (lvi.SubItems[1].Text != name) lvi.SubItems[1].Text = name;
            if (lvi.SubItems[2].Text != stText) lvi.SubItems[2].Text = stText;
            if (lvi.SubItems[3].Text != sp) lvi.SubItems[3].Text = sp;
            if (lvi.SubItems[4].Text != sizeText) lvi.SubItems[4].Text = sizeText;
            if (lvi.SubItems[5].Text != detail) lvi.SubItems[5].Text = detail;
        }

        TransferTaskItem GetSelQueue() { return _qList.SelectedItems.Count > 0 ? (_qList.SelectedItems[0].Tag as TransferTaskItem) : null; }

        void UpdateQueueButtons()
        {
            var it = GetSelQueue();
            _btnQCopy.Enabled = (it != null && (!string.IsNullOrEmpty(it.ShareUrl) || !string.IsNullOrEmpty(it.DestDir)));
            _btnQOpen.Enabled = (it != null && (!string.IsNullOrEmpty(it.ShareUrl) || !string.IsNullOrEmpty(it.DestDir)));
            _btnQRetry.Enabled = (it != null && (it.Status == "failed" || it.Status == "cancelled"));
            _btnQCancel.Enabled = (it != null);
            if (it != null)
            {
                bool live = (it.Status == "pending" || it.Status == "running" || it.Status == "compressing" || it.Status == "uploading");
                _btnQCancel.Text = live ? "❌ 取消任务" : "🗑 移除记录";
            }
        }

        void SendDaemonAsync(DaemonCommand cmd)
        {
            ThreadPool.QueueUserWorkItem(_ => { DaemonClient.SendCommand(cmd, true); Thread.Sleep(150); UiInvoke(PollQueueOnce); });
        }

        void ToggleLane(string lane)
        {
            bool paused = (lane == "local") ? (_lastQueue != null && _lastQueue.LocalPaused) : (_lastQueue != null && _lastQueue.CloudPaused);
            SendDaemonAsync(new DaemonCommand { Action = paused ? "resume_lane" : "pause_lane", Lane = lane });
        }

        void CopyQueueUrl()
        {
            var it = GetSelQueue();
            if (it == null) return;
            string text = !string.IsNullOrEmpty(it.ShareUrl) ? it.ShareUrl : it.DestDir;
            if (!string.IsNullOrEmpty(text) && UiTheme.CopyTextSafe(text))
            {
                _lblQFooter.ForeColor = UiTheme.Success;
                _lblQFooter.Text = "✔ 已复制：" + FormatUtil.Ellipsis(text, 64);
            }
        }

        void OpenQueueTarget()
        {
            var it = GetSelQueue();
            if (it == null) return;
            if (!string.IsNullOrEmpty(it.ShareUrl)) UiTheme.OpenUrlSafe(it.ShareUrl);
            else if (!string.IsNullOrEmpty(it.DestDir) && Directory.Exists(it.DestDir))
                try { System.Diagnostics.Process.Start("explorer.exe", it.DestDir); } catch { }
        }

        void OnQueueCancelRemove(object sender, EventArgs e)
        {
            var it = GetSelQueue();
            if (it == null) return;
            bool live = (it.Status == "pending" || it.Status == "running" || it.Status == "compressing" || it.Status == "uploading");
            SendDaemonAsync(new DaemonCommand { Action = live ? "cancel" : "remove", TaskId = it.Id });
        }

        void OnQuickAddLocalCopy(object sender, EventArgs e)
        {
            using (var ofd = new OpenFileDialog { Title = "选择要极速复制的文件", Multiselect = true })
            {
                if (ofd.ShowDialog(this) != DialogResult.OK) return;
                string dest = FolderPicker.PickFolder("选择极速复制的目标文件夹");
                if (string.IsNullOrEmpty(dest)) return;
                var files = new List<string>(ofd.FileNames);
                if (_cfg.LocalUseFgWindow)
                {
                    using (var dlg = new LocalTransferForm(files, dest, false)) dlg.ShowDialog(this);
                    if (_cfg.Settings.EnableFastCopy) RefreshLocalHistoryAsync();
                }
                else
                {
                    _tabs.SelectedTab = _tabQueue;
                    SendDaemonAsync(new DaemonCommand { Action = "enqueue_local", Kind = "copy", Files = files, DestDir = dest });
                }
            }
        }

        void OnQuickAddCloudUpload(object sender, EventArgs e)
        {
            using (var ofd = new OpenFileDialog { Title = "选择加入云端后台队列的视频或文件", Multiselect = true, Filter = "视频文件|*.mp4;*.mkv;*.mov;*.avi;*.wmv;*.flv;*.webm;*.m4v;*.ts|所有文件|*.*" })
            {
                if (ofd.ShowDialog(this) != DialogResult.OK) return;
                EnqueueCloudFiles(new List<string>(ofd.FileNames));
            }
        }

        void EnqueueCloudFiles(List<string> files)
        {
            int[] dMap = { 1, 3, 7, 30, 0 };
            int days = dMap[Math.Max(0, Math.Min(4, _cboDays.SelectedIndex))];
            string preset = FfmpegCompressor.Presets[Math.Max(0, Math.Min(FfmpegCompressor.Presets.Length - 1, _cboPreset.SelectedIndex))].Id;
            _tabs.SelectedTab = _tabQueue;
            SendDaemonAsync(new DaemonCommand { Action = "enqueue_cloud", Files = files, Days = days, Compress = _chkCompress.Checked, Preset = preset });
        }

        void OnPickForegroundUpload(object sender, EventArgs e)
        {
            using (var ofd = new OpenFileDialog { Title = "选择要前台上传的视频", Multiselect = true, Filter = "视频文件|*.mp4;*.mkv;*.mov;*.avi;*.wmv;*.flv;*.webm;*.m4v;*.ts|所有文件|*.*" })
            {
                if (ofd.ShowDialog(this) != DialogResult.OK) return;
                int[] dMap = { 1, 3, 7, 30, 0 };
                var opts = new UploadLaunchOptions
                {
                    Files = new List<string>(ofd.FileNames),
                    Days = dMap[Math.Max(0, Math.Min(4, _cboDays.SelectedIndex))],
                    CompressEnabled = _chkCompress.Checked,
                    PresetId = FfmpegCompressor.Presets[Math.Max(0, Math.Min(FfmpegCompressor.Presets.Length - 1, _cboPreset.SelectedIndex))].Id,
                    AutoStart = true
                };
                using (var dlg = new UploadForm(_cfg, opts)) dlg.ShowDialog(this);
                _cfg = AppConfig.LoadUnified();
                RefreshCloudListAsync();
            }
        }

        void OnFormDragDrop(object sender, DragEventArgs e)
        {
            var arr = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (arr == null || arr.Length == 0) return;

            if (_tabs.SelectedTab == _tabTools || !_cfg.Settings.EnableAltare)
            {
                _txtToolTarget.Text = arr[0];
                using (var u = new UnlockerForm(arr[0])) u.ShowDialog(this);
                return;
            }
            var files = new List<string>();
            foreach (string p in arr) if (File.Exists(p)) files.Add(p);
            if (files.Count > 0) EnqueueCloudFiles(files);
        }

        // =====================================================================
        // 云端文件列表操作
        // =====================================================================
        void RefreshCloudListAsync()
        {
            if (!_cfg.HasCloudCredentials()) { _lblQuotaText.Text = string.Format("尚未配置 {0} 密钥（点击「⚙ 配置云商」或右上角统一设置）", _cfg.ProviderShortName); return; }
            if (_cloudCts != null) { try { _cloudCts.Cancel(); } catch { } }
            _cloudCts = new CancellationTokenSource();
            var ct = _cloudCts.Token;
            _btnCloudRefresh.Enabled = false;
            _lblCloudFooter.ForeColor = UiTheme.Primary;
            _lblCloudFooter.Text = string.Format("正在刷新 {0} ({1}) 文件列表...", _cfg.ProviderShortName, _cfg.Bucket);

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var s3 = new S3Client(_cfg);
                    var items = s3.ListObjects(ct);
                    var hist = HistoryStore.LoadMap();
                    var missing = new List<S3ObjectItem>();
                    foreach (var it in items)
                    {
                        HistoryEntry he;
                        if (hist.TryGetValue(it.Key, out he) && !string.IsNullOrEmpty(he.OrigName)) { it.OrigName = he.OrigName; it.MetaResolved = true; }
                        else missing.Add(it);
                    }
                    UiInvoke(() =>
                    {
                        _cloudItems = items;
                        long sum = 0; foreach (var x in items) sum += x.Size;
                        long quotaBytes = _cfg.CloudQuotaBytes;
                        if (quotaBytes > 0)
                        {
                            double pct = Math.Min(1.0, (double)sum / quotaBytes);
                            _quotaBar.Value = (int)(pct * 1000);
                            _lblQuotaText.Text = string.Format("已用 {0} / {1:F0} GB（{2:F1}%）· {3} 个文件",
                                FormatUtil.FormatBytes(sum), _cfg.CloudQuotaGb, pct * 100.0, items.Count);
                        }
                        else
                        {
                            _quotaBar.Value = 0;
                            _lblQuotaText.Text = string.Format("已用 {0}（未设配额上限）· {1} 个文件",
                                FormatUtil.FormatBytes(sum), items.Count);
                        }
                        RenderCloudList();
                        _btnCloudRefresh.Enabled = true;
                        _lblCloudFooter.ForeColor = UiTheme.Success;
                        _lblCloudFooter.Text = string.Format("✔ 共 {0} 个云端文件（{1}）", items.Count, _cfg.ProviderShortName);
                    });

                    if (missing.Count > 0)
                    {
                        int n = Math.Min(missing.Count, 40), resolved = 0, nextIdx = 0;
                        int workers = Math.Min(5, n);
                        var threads = new Thread[workers];
                        for (int w = 0; w < workers; w++)
                        {
                            threads[w] = new Thread(() =>
                            {
                                while (!ct.IsCancellationRequested)
                                {
                                    int idx = Interlocked.Increment(ref nextIdx) - 1;
                                    if (idx >= n) break;
                                    var item = missing[idx];
                                    try
                                    {
                                        string orig = s3.HeadOrigFileName(item.Key, ct);
                                        if (!string.IsNullOrEmpty(orig))
                                        {
                                            item.OrigName = orig;
                                            Interlocked.Increment(ref resolved);
                                            HistoryStore.Upsert(new HistoryEntry
                                            {
                                                Key = item.Key,
                                                OrigName = orig,
                                                Size = item.Size,
                                                OrigSize = item.Size,
                                                Days = item.ParseRetentionDays(),
                                                UploadedUtc = item.LastModifiedUtc.ToString("o")
                                            });
                                        }
                                    }
                                    catch { }
                                }
                            }) { IsBackground = true };
                            threads[w].Start();
                        }
                        for (int w = 0; w < workers; w++) threads[w].Join();
                        if (!ct.IsCancellationRequested && resolved > 0) UiInvoke(RenderCloudList);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    UiInvoke(() => { _btnCloudRefresh.Enabled = true; _lblCloudFooter.ForeColor = UiTheme.Danger; _lblCloudFooter.Text = "刷新失败：" + FormatUtil.Ellipsis(ex.Message, 60); });
                }
            });
        }

        void RenderCloudList()
        {
            string kw = (_txtSearch.Text ?? "").Trim();
            int[] fMap = { 0, 1, 3, 7, 30, -1 };
            int fd = fMap[Math.Max(0, Math.Min(5, _cboFilterDays.SelectedIndex))];
            var list = new List<S3ObjectItem>();
            foreach (var it in _cloudItems)
            {
                if (fd > 0 && it.ParseRetentionDays() != fd) continue;
                if (fd == -1 && it.ParseRetentionDays() > 0) continue;
                if (!string.IsNullOrEmpty(kw) && it.DisplayName.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0 && it.Key.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0) continue;
                list.Add(it);
            }
            list.Sort((a, b) =>
            {
                int c = _cloudSortCol == 0 ? string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase)
                    : (_cloudSortCol == 1 ? a.Size.CompareTo(b.Size) : a.LastModifiedUtc.CompareTo(b.LastModifiedUtc));
                return _cloudSortAsc ? c : -c;
            });

            _cloudList.BeginUpdate();
            _cloudList.Items.Clear();
            int idx = 0;
            foreach (var it in list)
            {
                int d = it.ParseRetentionDays();
                var lvi = new ListViewItem(it.DisplayName) { Tag = it };
                lvi.SubItems.Add(FormatUtil.FormatBytes(it.Size));
                lvi.SubItems.Add(d > 0 ? (d + " 天") : "未分组");
                lvi.SubItems.Add(it.LastModifiedUtc == DateTime.MinValue ? "--" : it.LastModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
                lvi.SubItems.Add(FormatUtil.FormatRemainingTime(it.LastModifiedUtc, d));
                lvi.SubItems.Add(it.Key);
                if (idx++ % 2 == 1) lvi.BackColor = Color.FromArgb(248, 250, 252);
                _cloudList.Items.Add(lvi);
            }
            _cloudList.EndUpdate();
            UpdateCloudButtons();
        }

        List<S3ObjectItem> GetSelCloud()
        {
            var r = new List<S3ObjectItem>();
            foreach (ListViewItem lvi in _cloudList.SelectedItems) { var x = lvi.Tag as S3ObjectItem; if (x != null) r.Add(x); }
            return r;
        }

        void UpdateCloudButtons()
        {
            int n = _cloudList.SelectedItems.Count;
            _btnCloudCopy.Enabled = n > 0; _btnCloudOpen.Enabled = n == 1; _btnCloudDetail.Enabled = n == 1; _btnCloudDelete.Enabled = n > 0;
        }

        void CopyCloudLinksAsync()
        {
            var sel = GetSelCloud(); if (sel.Count == 0) return;
            _btnCloudCopy.Enabled = false; _lblCloudFooter.Text = "正在生成分享链接...";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var s3 = new S3Client(_cfg);
                string clip;
                if (sel.Count == 1)
                {
                    int d = sel[0].ParseRetentionDays();
                    var res = ShortLinkService.BuildShareLink(_cfg, s3, sel[0].Key, d > 0 ? d : 7, null);
                    clip = res.ShareUrl;
                }
                else
                {
                    var sb = new StringBuilder();
                    foreach (var it in sel)
                    {
                        int d = it.ParseRetentionDays();
                        sb.AppendLine(it.DisplayName);
                        sb.AppendLine(ShortLinkService.BuildShareLink(_cfg, s3, it.Key, d > 0 ? d : 7, null).ShareUrl);
                        sb.AppendLine();
                    }
                    clip = sb.ToString().Trim();
                }
                UiInvoke(() => { UiTheme.CopyTextSafe(clip); _lblCloudFooter.ForeColor = UiTheme.Success; _lblCloudFooter.Text = "✔ 分享链接已复制到剪贴板"; UpdateCloudButtons(); });
            });
        }

        void OpenCloudInBrowserAsync()
        {
            var sel = GetSelCloud(); if (sel.Count != 1) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                int d = sel[0].ParseRetentionDays();
                UiTheme.OpenUrlSafe(ShortLinkService.BuildShareLink(_cfg, new S3Client(_cfg), sel[0].Key, d > 0 ? d : 7, null).ShareUrl);
            });
        }

        void ShowCloudDetailAsync()
        {
            var sel = GetSelCloud(); if (sel.Count != 1) return;
            var it = sel[0];
            ThreadPool.QueueUserWorkItem(_ =>
            {
                int d = it.ParseRetentionDays();
                var res = ShortLinkService.BuildShareLink(_cfg, new S3Client(_cfg), it.Key, d > 0 ? d : 7, null);
                string info = string.Format("文件名：{0}\r\nKey：{1}\r\n大小：{2}\r\n剩余：{3}\r\n\r\n分享链接（{4}）：\r\n{5}",
                    it.DisplayName, it.Key, FormatUtil.FormatBytes(it.Size), FormatUtil.FormatRemainingTime(it.LastModifiedUtc, d), res.Note, res.ShareUrl);
                UiInvoke(() => ModernDialog.Show(this, "云端文件详情", info, ModernDialogType.Info, res.ShareUrl, res.ShareUrl));
            });
        }

        void DeleteCloudSelected()
        {
            var sel = GetSelCloud(); if (sel.Count == 0) return;
            if (MessageBox.Show(string.Format("确定从云端彻底删除选中的 {0} 个文件吗？", sel.Count), "确认删除", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            _btnCloudDelete.Enabled = false;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var s3 = new S3Client(_cfg); var keys = new List<string>();
                    foreach (var it in sel) { s3.DeleteObject(it.Key, CancellationToken.None); keys.Add(it.Key); }
                    HistoryStore.RemoveKeys(keys);
                    UiInvoke(() => { foreach (var it in sel) _cloudItems.Remove(it); RenderCloudList(); _lblCloudFooter.ForeColor = UiTheme.Success; _lblCloudFooter.Text = "✔ 删除成功"; });
                }
                catch (Exception ex) { UiInvoke(() => { UpdateCloudButtons(); ModernDialog.Show(this, "删除失败", ex.Message, ModernDialogType.Error); }); }
            });
        }

        void OnCleanMultipartClick(object sender, EventArgs e)
        {
            if (!_cfg.HasCloudCredentials()) return;
            _btnCleanParts.Enabled = false;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var s3 = new S3Client(_cfg);
                    var ups = s3.ListMultipartUploads(CancellationToken.None);
                    UiInvoke(() =>
                    {
                        _btnCleanParts.Enabled = true;
                        if (ups.Count == 0) { _lblCloudFooter.ForeColor = UiTheme.Success; _lblCloudFooter.Text = "✔ 云端无未完成分片残片"; return; }
                        if (MessageBox.Show(string.Format("发现 {0} 条未完成分片残片，是否立即清理？", ups.Count), "清理残片", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                        {
                            ThreadPool.QueueUserWorkItem(__ => { foreach (var u in ups) s3.AbortMultipartUpload(u.Key, u.UploadId); UiInvoke(() => _lblCloudFooter.Text = "✔ 已清理全部残片"); });
                        }
                    });
                }
                catch (Exception ex) { UiInvoke(() => { _btnCleanParts.Enabled = true; _lblCloudFooter.Text = "扫描失败：" + ex.Message; }); }
            });
        }

        // =====================================================================
        // 撤销树与本地历史逻辑
        // =====================================================================
        void RefreshLocalHistoryAsync()
        {
            if (_undoList == null) return;
            string keyword = (_txtUndoSearch != null) ? (_txtUndoSearch.Text ?? "").Trim() : "";
            int filterIdx = (_cboUndoFilter != null) ? _cboUndoFilter.SelectedIndex : 0;
            string stateFilter = "";
            if (filterIdx == 1) stateFilter = "applied";
            else if (filterIdx == 2) stateFilter = "undone";
            else if (filterIdx == 3) stateFilter = "issues";

            _lblHistStatus.Text = "正在加载 SQLite 撤销树...";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var snap = UndoTreeStore.LoadReadOnlySnapshot(keyword, stateFilter);
                UiInvoke(() => RenderUndoTreeSnapshot(snap, stateFilter));
            });
        }

        void RenderUndoTreeSnapshot(UndoTreeSnapshot snap, string stateFilter)
        {
            _lastUndoSnap = snap;
            if (!snap.Available)
            {
                _lblUndoPointer.ForeColor = UiTheme.Danger;
                _lblUndoPointer.Text = "撤销树数据库暂不可用：" + (snap.ProbeError ?? "winsqlite3.dll 未就绪");
                _lblHistStatus.Text = "当前处于降级模式：可点击「📜 旧引擎日志」或「↩ 撤销」使用旧版日志撤销。";
                _undoList.Items.Clear();
                UpdateUndoButtons();
                return;
            }

            UndoOpNode curNode = null;
            var childCounts = new Dictionary<long, int>();
            foreach (var n in snap.Nodes)
            {
                if (snap.CurrentOpId.HasValue && n.Id == snap.CurrentOpId.Value) curNode = n;
                long pKey = n.ParentId ?? 0;
                int cnt;
                childCounts.TryGetValue(pKey, out cnt);
                childCounts[pKey] = cnt + 1;
            }
            long? activeChildId = (curNode != null) ? curNode.LastChildId : null;
            if (!snap.CurrentOpId.HasValue)
            {
                foreach (var n in snap.Nodes)
                {
                    if (!n.ParentId.HasValue && n.State == "undone") { activeChildId = n.Id; break; }
                }
            }

            if (snap.CurrentOpId.HasValue)
            {
                _lblUndoPointer.ForeColor = UiTheme.Teal;
                _lblUndoPointer.Text = curNode != null
                    ? string.Format("当前指针：#{0} · {1}    |    Vault：{2} 项 ({3})",
                        curNode.Id, curNode.Title ?? curNode.Kind,
                        snap.VaultEntryCount, FormatUtil.FormatBytes(snap.VaultTotalBytes))
                    : string.Format("当前指针：#{0}    |    Vault：{1} 项 ({2})",
                        snap.CurrentOpId.Value, snap.VaultEntryCount, FormatUtil.FormatBytes(snap.VaultTotalBytes));
            }
            else
            {
                _lblUndoPointer.ForeColor = UiTheme.TextSub;
                _lblUndoPointer.Text = snap.Nodes.Count == 0
                    ? "撤销树为空：通过右键或 Ctrl/Alt+C/V 进行本地复制、移动后将自动构建分支时间线。"
                    : string.Format("当前位于根节点（全部可撤销操作已回滚）    |    Vault：{0} 项 ({1})",
                        snap.VaultEntryCount, FormatUtil.FormatBytes(snap.VaultTotalBytes));
            }

            long? selId = null;
            var curSel = GetSelUndoNode();
            if (curSel != null) selId = curSel.Id;

            _undoList.BeginUpdate();
            _undoList.Items.Clear();

            foreach (var n in snap.Nodes)
            {
                if (stateFilter == "issues" && n.State != "failed" && n.State != "partially_applied" && n.State != "conflict" && n.State != "partially_undone")
                    continue;
                if ((stateFilter == "applied" || stateFilter == "undone") && n.State != stateFilter)
                    continue;

                bool isActiveChild = activeChildId.HasValue && n.Id == activeChildId.Value;
                int siblingBranches = 0;
                if (n.ParentId.HasValue) childCounts.TryGetValue(n.ParentId.Value, out siblingBranches);

                string ptr = n.IsCurrent ? "👉 当前" : (n.IsOnActiveChain ? "●" : (isActiveChild ? "↪ 下一步" : ""));
                string prefix = !string.IsNullOrEmpty(n.TreePrefix)
                    ? n.TreePrefix
                    : (new string(' ', Math.Min(n.TreeDepth, 8) * 3) + (n.TreeDepth > 0 ? "├─ " : ""));
                string icon = n.Kind == "move" ? "✂ " : (n.Kind == "delete" ? "🗑 " : "📄 ");
                string treeTitle = prefix + icon + (n.Title ?? n.Kind) + (siblingBranches > 1 ? string.Format("  [分支/{0}]", siblingBranches) : "");

                var lvi = new ListViewItem(ptr) { Tag = n };
                lvi.SubItems.Add(treeTitle);
                lvi.SubItems.Add(UndoTreeDetailForm.FormatKind(n.Kind));
                lvi.SubItems.Add(UndoTreeDetailForm.FormatState(n.State));
                lvi.SubItems.Add(string.Format("{0} 项 · {1}", n.ItemCount, FormatUtil.FormatBytes(n.TotalBytes)));
                lvi.SubItems.Add(n.TargetSummary ?? "");
                lvi.SubItems.Add(UndoTreeDetailForm.FormatTime(n.CreatedAt));

                if (n.IsCurrent)
                {
                    lvi.BackColor = Color.FromArgb(228, 244, 248);
                    lvi.ForeColor = UiTheme.Teal;
                    lvi.Font = UiTheme.FontBold(9F);
                }
                else if (n.State == "undone")
                {
                    lvi.ForeColor = UiTheme.TextSub;
                }
                else if (n.State == "failed" || n.State == "conflict")
                {
                    lvi.ForeColor = UiTheme.Danger;
                }
                else if (n.State == "partially_applied" || n.State == "partially_undone")
                {
                    lvi.ForeColor = UiTheme.Warning;
                }
                else if (isActiveChild)
                {
                    lvi.ForeColor = UiTheme.Primary;
                }

                if (selId.HasValue && n.Id == selId.Value) lvi.Selected = true;
                _undoList.Items.Add(lvi);
            }
            _undoList.EndUpdate();

            _lblHistStatus.Text = string.Format("已加载 {0} 条操作记录 · 数据库：{1}",
                _undoList.Items.Count, UndoTreeSchema.DbPath);
            UpdateUndoButtons();
        }

        UndoOpNode GetSelUndoNode()
        {
            if (_undoList == null || _undoList.SelectedItems.Count == 0) return null;
            return _undoList.SelectedItems[0].Tag as UndoOpNode;
        }

        void UpdateUndoButtons()
        {
            if (_btnUndoNode == null) return;
            bool avail = _lastUndoSnap != null && _lastUndoSnap.Available;
            var sel = GetSelUndoNode();

            bool hasActiveCur = false;
            bool hasRedoChild = false;
            UndoOpNode curNode = null;
            if (avail && _lastUndoSnap != null)
            {
                foreach (var n in _lastUndoSnap.Nodes)
                {
                    if (n.IsCurrent) { curNode = n; if (n.Undoable) hasActiveCur = true; }
                }
                if (curNode != null && curNode.LastChildId.HasValue) hasRedoChild = true;
                else if (!_lastUndoSnap.CurrentOpId.HasValue)
                {
                    foreach (var n in _lastUndoSnap.Nodes)
                    {
                        if (!n.ParentId.HasValue && n.State == "undone") { hasRedoChild = true; break; }
                    }
                }
            }

            _btnUndoNode.Enabled = !avail || hasActiveCur;
            _btnRedoNode.Enabled = avail && hasRedoChild;
            _btnJumpNode.Enabled = avail && sel != null && !sel.IsCurrent;
            _btnUndoDetail.Enabled = avail && sel != null;
            _btnVaultClean.Enabled = avail;
        }

        void OpenSelectedUndoDetail()
        {
            var n = GetSelUndoNode();
            if (n == null) return;
            using (var dlg = new UndoTreeDetailForm(n)) dlg.ShowDialog(this);
        }

        void OnUndoLastLocalClick(object sender, EventArgs e)
        {
            if (_lastUndoSnap != null && !_lastUndoSnap.Available)
            {
                if (MessageBox.Show("SQLite 撤销树不可用，是否使用旧引擎日志撤销最近一笔操作？", "撤销确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    string stdout, stderr;
                    int code = FastCopyBridge.RunEngineTool(new[] { "undo" }, out stdout, out stderr);
                    UiInvoke(() =>
                    {
                        ModernDialog.Show(this, code == 0 ? "撤销完成" : "撤销未执行",
                            string.IsNullOrEmpty(stdout) ? stderr : stdout,
                            code == 0 ? ModernDialogType.Success : ModernDialogType.Warning);
                        RefreshLocalHistoryAsync();
                    });
                });
                return;
            }
            if (MessageBox.Show("确定安全撤销当前指针所在的操作节点吗？\r\n（系统将校验目标指纹，防止误删用户外部修改的文件）",
                "撤销当前节点", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            ExecuteUndoTreeAction("undo_tree_undo", 0, "撤销完成");
        }

        void OnRedoNextLocalClick(object sender, EventArgs e)
        {
            if (MessageBox.Show("确定沿活跃分支重做下一步操作吗？", "重做操作", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            ExecuteUndoTreeAction("undo_tree_redo", 0, "重做完成");
        }

        void OnJumpSelectedNodeClick(object sender, EventArgs e)
        {
            var sel = GetSelUndoNode();
            if (sel == null || sel.IsCurrent) return;
            if (MessageBox.Show(string.Format("确定将目录状态安全跳转至节点 #{0}（{1}）吗？\r\n系统将通过最近公共祖先 (LCA) 自动回滚并重放到目标状态。",
                sel.Id, sel.Title ?? sel.Kind), "时间线分支跳转", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            ExecuteUndoTreeAction("undo_tree_jump", sel.Id, "节点跳转完成");
        }

        void ExecuteUndoTreeAction(string action, long opId, string okTitle)
        {
            _lblHistStatus.Text = "正在执行状态转换与指纹校验...";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var resp = DaemonClient.SendRequest(new DaemonCommand { Action = action, OpId = opId, Mode = "abort" }, true);
                UiInvoke(() =>
                {
                    if (resp != null && resp.HasConflict)
                    {
                        string mode, relocateDir;
                        if (!UndoConflictPrompt.Ask(this, resp.Message, resp.ConflictDetail, out mode, out relocateDir))
                        {
                            _lblHistStatus.Text = "已取消存在冲突的操作。";
                            return;
                        }
                        ThreadPool.QueueUserWorkItem(__ =>
                        {
                            var r2 = DaemonClient.SendRequest(new DaemonCommand
                            {
                                Action = action,
                                OpId = opId,
                                Mode = mode,
                                RelocateDir = relocateDir
                            }, true);
                            UiInvoke(() =>
                            {
                                ModernDialog.Show(this, (r2 != null && r2.Ok) ? okTitle : "执行提示",
                                    r2 != null ? r2.Message : "未返回响应",
                                    (r2 != null && r2.Ok) ? ModernDialogType.Success : ModernDialogType.Warning);
                                RefreshLocalHistoryAsync();
                            });
                        });
                        return;
                    }

                    ModernDialog.Show(this, (resp != null && resp.Ok) ? okTitle : "执行提示",
                        resp != null ? resp.Message : "无法连接守护进程",
                        (resp != null && resp.Ok) ? ModernDialogType.Success : ModernDialogType.Warning);
                    RefreshLocalHistoryAsync();
                });
            });
        }

        void OnViewLegacyEngineHistClick(object sender, EventArgs e)
        {
            _lblHistStatus.Text = "正在读取 FastCopyEngine 原始历史...";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string stdout, stderr;
                FastCopyBridge.RunEngineTool(new[] { "hist" }, out stdout, out stderr);
                string txt = string.IsNullOrEmpty(stdout) ? (string.IsNullOrEmpty(stderr) ? "（暂无旧引擎记录）" : stderr) : stdout;
                UiInvoke(() =>
                {
                    _lblHistStatus.Text = "就绪";
                    ModernDialog.Show(this, "FastCopyEngine 原始历史日志", txt, ModernDialogType.Info);
                });
            });
        }

        void OnComputeHashNowClick(object sender, EventArgs e)
        {
            string p = _txtToolTarget.Text.Trim().Trim('"');
            if (!File.Exists(p)) { ModernDialog.Show(this, "请选择文件", "请先选择一个有效的文件再计算校验值。", ModernDialogType.Info); return; }
            _txtHashResult.Text = "正在高速计算 MD5 与 SHA256，请稍候...";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string md5, sha256;
                    UnlockerEngine.ComputeFileHashes(p, out md5, out sha256);
                    string outText = string.Format("文件：{0}\r\n大小：{1}\r\n\r\nMD5   ：{2}\r\nSHA256：{3}",
                        Path.GetFileName(p), FormatUtil.FormatBytes(new FileInfo(p).Length), md5, sha256);
                    UiInvoke(() => { _txtHashResult.Text = outText; UiTheme.CopyTextSafe(md5); });
                }
                catch (Exception ex) { UiInvoke(() => _txtHashResult.Text = "计算失败：" + ex.Message); }
            });
        }

        void OpenLogInNotepad(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                ModernDialog.Show(this, "日志尚不存在", "当前还没有生成该日志文件：\n" + path, ModernDialogType.Info);
                return;
            }
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
        }

        void OnRunClipProbeNow(object sender, EventArgs e)
        {
            string probe = AppPaths.ClipProbeExe;
            if (!File.Exists(probe))
            {
                _txtHashResult.Text = "未找到 ClipProbe.exe，请重新运行安装脚本编译。";
                return;
            }
            _txtHashResult.Text = "正在抓取当前剪贴板底层快照...";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo(probe)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        StandardOutputEncoding = Encoding.UTF8
                    };
                    using (var p = System.Diagnostics.Process.Start(psi))
                    {
                        string text = p.StandardOutput.ReadToEnd();
                        p.WaitForExit(5000);
                        UiInvoke(() => _txtHashResult.Text = text);
                    }
                }
                catch (Exception ex) { UiInvoke(() => _txtHashResult.Text = "取证失败：" + ex.Message); }
            });
        }

        void RefreshModuleSummary()
        {
            var s = _cfg.Settings;
            string ff = FfmpegCompressor.FindFfmpeg(_cfg.FfmpegPath);
            bool daemonRunning = DaemonClient.IsDaemonRunning();
            bool cgRunning = System.Diagnostics.Process.GetProcessesByName("ClipGuard").Length > 0;
            if (_lblClipGuardState != null)
            {
                _lblClipGuardState.ForeColor = cgRunning ? UiTheme.Success : UiTheme.TextSub;
                _lblClipGuardState.Text = cgRunning
                    ? "● 运行中：正在后台监控剪贴板编码/富文本异常，并启用网易 UU 远程双连回环自动断环。"
                    : "○ 未运行：点击右侧按钮立即启用剪贴板监控与 UU 自动断环。";
                _btnToggleClipGuard.Text = cgRunning ? "⏹ 停止守护" : "▶ 启动守护";
            }

            if (_lblOvHealth != null)
            {
                _suppressOverviewEvents = true;
                try
                {
                    _chkOvFastCopy.Checked = s.EnableFastCopy;
                    _chkOvLocalFg.Checked = _cfg.LocalUseFgWindow;
                    _chkOvLocalFg.Enabled = s.EnableFastCopy;
                    _chkOvCloud.Checked = s.EnableAltare;
                    _chkOvUnlocker.Checked = s.EnableUnlocker;
                    _chkOvClipGuard.Checked = s.EnableClipGuard;
                    _chkOvQuickTools.Checked = s.EnableQuickTools;
                    _chkOvTopCopyPath.Checked = _cfg.EnableTopCopyPath;
                    _btnOvCloudMgr.Enabled = s.EnableAltare;
                    _btnOvHistory.Enabled = s.EnableFastCopy;
                    bool legacyExists = LegacyFastCopyCleaner.IsInstalled();
                    _btnOvCleanLegacy.Text = legacyExists ? "🧹 卸载旧版 FastCopy" : "✔ 未见旧版 FastCopy";
                    _btnOvCleanLegacy.BackColor = legacyExists ? UiTheme.WarningSoft : UiTheme.BtnNeutral;
                    _btnOvCleanLegacy.ForeColor = legacyExists ? UiTheme.Warning : UiTheme.TextSub;
                }
                finally { _suppressOverviewEvents = false; }

                var hubSync = ProxyHubConfig.Load();
                string syncCh = (hubSync.SyncChannel ?? "s3").ToLowerInvariant();
                string syncSummary = CloudAuthClient.GetProviderLabel(syncCh);
                if (syncCh == "onedrive" || syncCh == "gdrive" || syncCh == "baidu" || syncCh == "dropbox")
                {
                    var acct = CloudAccountStore.GetProfile(syncCh);
                    syncSummary = (acct != null && acct.IsBound)
                        ? (CloudAuthClient.GetProviderLabel(syncCh) + "✔")
                        : (CloudAuthClient.GetProviderLabel(syncCh) + "未绑");
                }

                _lblOvHealth.Text = string.Format(
                    "托盘：{0} | ClipGuard：{1} | 热键：{2}/{3}/{4} | 云存储：{5} | 云同步：{6}",
                    daemonRunning ? "●运行中" : "○未启动",
                    cgRunning ? "●监控中" : "○未启动",
                    s.HkCopy.Display(), s.HkCut.Display(), s.HkPaste.Display(),
                    s.EnableAltare ? (_cfg.HasCloudCredentials() ? (_cfg.ProviderShortName + "就绪") : (_cfg.ProviderShortName + "待配")) : "关",
                    syncSummary);

                _lblOvFastCopyDesc.Text = string.Format(
                    "• 当前模式：{0}\r\n" +
                    "• 全局热键：复制 {1} / 剪切 {2} / 粘贴 {3}\r\n" +
                    "• 特性：多线程磁盘 IO、SSD/HDD 自适应与安全撤销日志。",
                    _cfg.LocalUseFgWindow ? "触发后弹出独立紧凑进度窗" : "直接入后台本地泳道静默排队",
                    s.HkCopy.Display(), s.HkCut.Display(), s.HkPaste.Display());

                _lblOvCloudDesc.Text = s.EnableAltare
                    ? string.Format(
                        "• 当前服务商：{0}（{1}）\r\n" +
                        "• 凭证状态：{2}\r\n" +
                        "• FFmpeg：{3}  |  短链模式：{4}\r\n" +
                        "支持 Altare U3、甲骨文云（Oracle Cloud）、Cloudflare R2、AWS S3 与 MinIO。",
                        _cfg.ProviderShortName, _cfg.CloudPathStyle ? "Path-Style" : "Virtual-Hosted",
                        _cfg.HasCloudCredentials() ? ("已连接桶 " + _cfg.Bucket) : "尚未填写密钥（点击下方按钮配置）",
                        string.IsNullOrEmpty(ff) ? "未检测到（可直传）" : Path.GetFileName(ff),
                        _cfg.ShortLinkMode)
                    : "已关闭云端分享功能：\r\n• 右键菜单不再显示云端上传选项；\r\n• 控制中心自动隐藏云端页签，不再提示密钥配置。\r\n如后续使用甲骨文云、R2 或 Altare，可随时在此重新勾选开启。";

                _lblOvUnlockerDesc.Text = string.Format(
                    "• 基于 Windows 官方 Restart Manager（rstrtmgr.dll），无需内核驱动。\r\n" +
                    "• 快捷键：一键解锁 {0} / 解锁并粉碎 {1}\r\n" +
                    "• 自动识别系统关键进程并默认取消勾选以防误杀，支持管理员重检。",
                    s.HkUnlock.Display(), s.HkShred.Display());

                var pinnedNames = new List<string>();
                if (s.TopMenuItems != null)
                {
                    foreach (var te in s.TopMenuItems)
                    {
                        if (te == null || !te.Enabled) continue;
                        var def = TopMenuCatalog.Find(te.Id);
                        if (def == null || !TopMenuCatalog.IsModuleEnabled(s, def.Module)) continue;
                        pinnedNames.Add(!string.IsNullOrEmpty(te.CustomLabel) ? te.CustomLabel.Trim() : def.DefaultLabel);
                    }
                }
                string pinnedText = pinnedNames.Count > 0 ? string.Join("、", pinnedNames.ToArray()) : "无";

                _lblOvToolsDesc.Text = string.Format(
                    "• ClipGuard：{0}  |  外置右键（{1} 项）：{2}",
                    cgRunning ? "● 监控中（事件驱动）" : (s.EnableClipGuard ? "已启用" : "已关闭"),
                    pinnedNames.Count, FormatUtil.Ellipsis(pinnedText, 44));
            }

            _lblModuleSummary.Text = string.Format(
                "• 快捷键（{0}）：复制 {1} / 剪切 {2} / 粘贴 {3} | 一键解锁 {4} / 解锁粉碎 {5}\r\n" +
                "• FastCopy & Unlocker ：FastCopy({6} · {7}) · Unlocker({8}) · 快捷工具({9})\r\n" +
                "• 云端存储 & FFmpeg   ：{10} · 桶 {11}（{12}）· FFmpeg：{13}\r\n" +
                "• 剪贴板守护 & 日志   ：ClipGuard({14}) · 日志目录 {15}",
                s.EnableFastCopyHotkeys ? "已开启" : "已关闭",
                s.HkCopy.Display(), s.HkCut.Display(), s.HkPaste.Display(),
                s.HkUnlock.Display(), s.HkShred.Display(),
                s.EnableFastCopy ? "开" : "关", _cfg.LocalUseFgWindow ? "独立进度窗" : "后台队列",
                s.EnableUnlocker ? "开" : "关", s.EnableQuickTools ? "开" : "关",
                s.EnableAltare ? _cfg.ProviderShortName : "已关闭",
                _cfg.HasCloudCredentials() ? _cfg.Bucket : "未配置", _cfg.ShortLinkMode,
                string.IsNullOrEmpty(ff) ? "未检测到" : Path.GetFileName(ff),
                cgRunning ? "运行中 + UU断环" : "未运行",
                AppPaths.LogDir);
        }

        void OnCleanLegacyFastCopyClick(object sender, EventArgs e)
        {
            if (!LegacyFastCopyCleaner.IsInstalled())
            {
                ModernDialog.Show(this, "未检测到旧版 FastCopy", "本机未发现旧版 FastCopyLite 残留进程、右键菜单或自启项。", ModernDialogType.Info);
                return;
            }
            var r = MessageBox.Show(
                "即将卸载旧版 FastCopyLite：\n• 停止旧托盘 FastCopyHotkey / FastCopyGUI 进程\n• 清除旧版 HKCU 右键菜单（快速复制到/复制路径/MD5/撤销）\n• 移除旧开机自启及旧 bin 目录\n• 自动保留本地撤销历史 history.json\n\n确定立即卸载吗？",
                "卸载旧版 FastCopyLite", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;

            string summary = LegacyFastCopyCleaner.UninstallLegacy(true);
            RegistryMenuManager.ApplyMenus(_cfg.Settings, Application.ExecutablePath);
            RefreshModuleSummary();
            ModernDialog.Show(this, "旧版 FastCopy 卸载完成", summary, ModernDialogType.Success);
        }

        void LayoutTopBar()
        {
            if (_topBar == null || _btnSettings == null) return;
            int right = _topBar.ClientSize.Width - 12;
            const int gap = 6;
            const int y = 12;

            right -= _btnSettings.Width;
            _btnSettings.Location = new Point(right, y);

            if (_btnStartDaemon != null && _btnStartDaemon.Visible)
            {
                right -= gap + _btnStartDaemon.Width;
                _btnStartDaemon.Location = new Point(right, y);
            }

            if (_btnCheckUpdate != null)
            {
                right -= gap + _btnCheckUpdate.Width;
                _btnCheckUpdate.Location = new Point(right, y);
            }

            if (_btnAccountSync != null)
            {
                right -= gap + _btnAccountSync.Width;
                _btnAccountSync.Location = new Point(right, y);
            }

            if (_btnDeviceTransfer != null)
            {
                right -= gap + _btnDeviceTransfer.Width;
                _btnDeviceTransfer.Location = new Point(right, y);
            }

            if (_searchHost != null && _lblApp != null)
            {
                const int targetW = 156;
                int minX = _lblApp.Right + 12;
                int maxX = right - 12 - targetW;
                int idealX = (_topBar.ClientSize.Width - targetW) / 2;
                if (maxX >= minX)
                {
                    _searchHost.Visible = true;
                    if (_searchHost.Width != targetW)
                    {
                        _searchHost.Size = new Size(targetW, _searchHost.Height);
                        if (_txtTopSearch != null) _txtTopSearch.Width = targetW - 36;
                    }
                    _searchHost.Location = new Point(Math.Max(minX, Math.Min(maxX, idealX)), y);
                }
                else
                {
                    int availW = right - 12 - minX;
                    _searchHost.Visible = availW >= 96;
                    if (_searchHost.Visible)
                    {
                        _searchHost.Location = new Point(minX, y);
                        _searchHost.Size = new Size(Math.Min(156, availW), _searchHost.Height);
                        if (_txtTopSearch != null) _txtTopSearch.Width = Math.Max(60, _searchHost.Width - 36);
                    }
                }
            }
        }

        void TriggerTopBarSearch()
        {
            string q = _txtTopSearch != null ? (_txtTopSearch.Text ?? "").Trim() : "";
            OpenSettingsAtTab(0, true, q);
            if (_txtTopSearch != null) _txtTopSearch.Text = "";
        }

        void OpenSettingsAtTab(int tabIndex)
        {
            OpenSettingsAtTab(tabIndex, false, null);
        }

        void OpenSettingsAtTab(int tabIndex, bool focusSearch)
        {
            OpenSettingsAtTab(tabIndex, focusSearch, null);
        }

        void OpenSettingsAtTab(int tabIndex, bool focusSearch, string initialSearchQuery)
        {
            using (var dlg = new SettingsForm(_cfg, tabIndex, focusSearch, initialSearchQuery))
            {
                if (dlg.ShowDialog(this) == DialogResult.OK && dlg.SavedConfig != null)
                    _cfg = dlg.SavedConfig;
                else
                    _cfg = AppConfig.LoadUnified();
                PopulateCloudProviderCombo();
                SyncModuleVisibility();
                RefreshModuleSummary();
                if (_proxyHubCtrl != null) _proxyHubCtrl.RefreshSyncState();
                if (_cfg.Settings.EnableAltare && _cfg.HasCloudCredentials()) RefreshCloudListAsync();
            }
        }

        void OnOpenSettings(object sender, EventArgs e)
        {
            OpenSettingsAtTab(0);
        }

        void UiInvoke(Action a) { if (IsDisposed || !IsHandleCreated) return; try { if (InvokeRequired) BeginInvoke(a); else a(); } catch { } }
    }
}
