// ProxyHubControl.cs
// 右键菜单工具箱 —「🌐 代理与资源中心」页签控件（纯 Dock + TableLayoutPanel 响应式布局，适配任意 DPI 与缩放窗口）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace ContextToolbox
{
    internal class ProxyHubControl : UserControl
    {
        readonly Func<AppConfig> _getAppConfig;
        ProxyHubConfig _hubCfg;
        List<ResourcePackageItem> _catalog = new List<ResourcePackageItem>();
        CancellationTokenSource _dlCts;

        // 顶部：智能代理启动区
        Label _lblProxyStatus;
        Label _lblSubProbeBadge;
        ComboBox _cboProxyMode;
        TextBox _txtManualProxy;
        TextBox _txtNoProxy;

        // 中左：资源下载中心
        DoubleBufferedListView _resList;
        SmoothProgressBar _resBar;
        Label _lblResStatus;
        Button _btnResDownload;
        Button _btnResLocalZip;
        Button _btnResCancel;
        Button _btnResLaunch;
        Button _btnResOpenDir;
        Button _btnResRefresh;
        Button _btnResMirrors;

        // 中右：全工具箱 + V2rayN / SubProbe 统一加密云同步
        TextBox _txtV2Dir;
        ComboBox _cboSyncChannel;
        TextBox _txtSyncTarget;
        TextBox _txtWebDavUser;
        TextBox _txtWebDavPass;
        TextBox _txtSyncPwd;
        CheckBox _chkScopeToolbox, _chkScopeAudit, _chkScopeV2rayN, _chkScopeSubProbe;
        CheckBox _chkCloseV2OnRestore;
        Label _lblSyncStatus;
        Button _btnSyncPush;
        Button _btnSyncPull;

        public ProxyHubControl(Func<AppConfig> getAppConfig)
        {
            _getAppConfig = getAppConfig;
            _hubCfg = ProxyHubConfig.Load();
            SuspendLayout();
            Dock = DockStyle.Fill;
            BackColor = UiTheme.Bg;
            DoubleBuffered = true;
            BuildUi();
            ResumeLayout(false);
            PerformLayout();
            Load += (s, e) => RefreshAllState(false);
        }

        static Panel CreateCard(Padding margin)
        {
            var p = new Panel { Dock = DockStyle.Fill, Margin = margin, BackColor = UiTheme.CardBg, Padding = new Padding(12, 10, 12, 10) };
            p.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, p.ClientRectangle, UiTheme.CardBorder, 6);
            p.Resize += (s, e) => p.Invalidate();
            return p;
        }

        static Button MakeFlowBtn(string text, int w, int h, Color bg, Color fg, bool bold)
        {
            var b = UiTheme.CreateButton(text, 0, 0, w, h, bg, fg, bold);
            b.Margin = new Padding(0, 0, 8, 6);
            return b;
        }

        void BuildUi()
        {
            var rootLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                Padding = new Padding(4),
                BackColor = UiTheme.Bg
            };
            rootLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rootLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

            // =================================================================
            // 卡片 1：智能代理化启动器（自适应高度与宽度，绝不截断）
            // =================================================================
            var cardLauncher = CreateCard(new Padding(0, 0, 0, 8));
            cardLauncher.AutoSize = true;
            cardLauncher.AutoSizeMode = AutoSizeMode.GrowAndShrink;

            var launcherRows = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 1,
                RowCount = 4,
                BackColor = UiTheme.CardBg
            };
            launcherRows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));

            // Row 0: 标题 + 代理状态 + SubProbe 状态
            var headerRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 0, 0, 6) };
            headerRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            headerRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            headerRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            var lblLTitle = new Label
            {
                AutoSize = true,
                Font = UiTheme.FontBold(9.6F),
                ForeColor = UiTheme.Primary,
                Text = "🚀 智能代理化启动器（免 DLL 注入）",
                Margin = new Padding(0, 2, 10, 0)
            };

            _lblProxyStatus = new Label
            {
                Dock = DockStyle.Fill,
                MinimumSize = new Size(180, 22),
                Font = UiTheme.FontRegular(8.4F),
                BackColor = UiTheme.SuccessSoft,
                ForeColor = UiTheme.Success,
                TextAlign = ContentAlignment.MiddleCenter,
                Text = "正在嗅探本机活跃代理...",
                Margin = new Padding(0, 0, 8, 0)
            };

            _lblSubProbeBadge = new Label
            {
                AutoSize = false,
                Size = new Size(176, 22),
                Font = UiTheme.FontRegular(8.3F),
                BackColor = UiTheme.BtnNeutral,
                ForeColor = UiTheme.TextSub,
                TextAlign = ContentAlignment.MiddleCenter,
                Text = "○ SubProbe 未运行"
            };
            headerRow.Controls.Add(lblLTitle, 0, 0);
            headerRow.Controls.Add(_lblProxyStatus, 1, 0);
            headerRow.Controls.Add(_lblSubProbeBadge, 2, 0);

            // Row 1: 快捷按钮流式排布（窗口窄时自动换行，永不裁切）
            var btnFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = true,
                FlowDirection = FlowDirection.LeftToRight,
                Margin = new Padding(0, 0, 0, 4)
            };

            var btnLaunchAgy = MakeFlowBtn("🚀 代理启动 Antigravity", 162, 30, UiTheme.Primary, Color.White, true);
            btnLaunchAgy.Click += (s, e) => OnLaunchPreset("Antigravity", ProxyLauncherEngine.FindAntigravityExe(), true, false);

            var btnLaunchOc = MakeFlowBtn("🚀 代理启动 OpenCode", 156, 30, UiTheme.Teal, Color.White, true);
            btnLaunchOc.Click += (s, e) => OnLaunchPreset("OpenCode", ProxyLauncherEngine.FindOpenCodeExe(), false, true);

            var btnLaunchAny = MakeFlowBtn("📂 选任意 EXE 走代理", 142, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnLaunchAny.Click += OnLaunchAnyExe;

            var btnStartSubProbe = MakeFlowBtn("⚡ 启动/打开 SubProbe 面板", 184, 30, UiTheme.Success, Color.White, true);
            btnStartSubProbe.Click += OnStartSubProbe;

            var btnStopSubProbe = MakeFlowBtn("■ 停用 SubProbe", 114, 30, UiTheme.DangerSoft, UiTheme.Danger, false);
            btnStopSubProbe.Click += (s, e) => { ResourceCenterEngine.StopSubProbeIfRunning(); RefreshProxyAndSubProbeBadge(); };

            var btnCtxMgr = MakeFlowBtn("🧹 系统右键管理", 122, 30, UiTheme.PurpleSoft, UiTheme.Purple, true);
            btnCtxMgr.Click += OnOpenContextMenuManager;

            var btnReDetect = MakeFlowBtn("🔄 重新探测", 94, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnReDetect.Click += (s, e) => RefreshProxyAndSubProbeBadge();

            btnFlow.Controls.AddRange(new Control[] { btnLaunchAgy, btnLaunchOc, btnLaunchAny, btnStartSubProbe, btnStopSubProbe, btnCtxMgr, btnReDetect });

            // Row 2: 策略与 NO_PROXY 行
            var cfgRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 6, RowCount = 1, Margin = new Padding(0, 0, 0, 4) };
            cfgRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            cfgRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 180F));
            cfgRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 168F));
            cfgRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            cfgRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            cfgRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 78F));

            var lblMode = new Label { AutoSize = true, Text = "策略:", ForeColor = UiTheme.TextSub, Margin = new Padding(0, 5, 4, 0) };
            _cboProxyMode = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(0, 1, 6, 0) };
            _cboProxyMode.Items.AddRange(new object[] { "自动嗅探 (V2rayN/Throne)", "手动指定固定代理" });
            _cboProxyMode.SelectedIndex = string.Equals(_hubCfg.ProxyMode, "manual", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            _cboProxyMode.SelectedIndexChanged += (s, e) => _txtManualProxy.Enabled = (_cboProxyMode.SelectedIndex == 1);

            _txtManualProxy = new TextBox { Dock = DockStyle.Fill, Text = _hubCfg.ManualProxy, Enabled = (_cboProxyMode.SelectedIndex == 1), Margin = new Padding(0, 1, 8, 0) };
            UiTheme.SetPlaceholder(_txtManualProxy, "socks5://127.0.0.1:10808");

            var lblNoProxy = new Label { AutoSize = true, Text = "直连白名单:", ForeColor = UiTheme.TextSub, Margin = new Padding(0, 5, 4, 0) };
            _txtNoProxy = new TextBox { Dock = DockStyle.Fill, Text = _hubCfg.NoProxy, Margin = new Padding(0, 1, 8, 0) };

            var btnSaveProxy = UiTheme.CreateButton("💾 保存", 0, 0, 72, 24, UiTheme.PrimarySoft, UiTheme.Primary, true);
            btnSaveProxy.Dock = DockStyle.Fill;
            btnSaveProxy.Margin = new Padding(0);
            btnSaveProxy.Click += (s, e) =>
            {
                SaveHubInputs();
                RefreshProxyAndSubProbeBadge();
                ModernDialog.Show(FindForm(), "已保存", "代理嗅探策略与 NO_PROXY 白名单已保存。", ModernDialogType.Success);
            };

            cfgRow.Controls.Add(lblMode, 0, 0);
            cfgRow.Controls.Add(_cboProxyMode, 1, 0);
            cfgRow.Controls.Add(_txtManualProxy, 2, 0);
            cfgRow.Controls.Add(lblNoProxy, 3, 0);
            cfgRow.Controls.Add(_txtNoProxy, 4, 0);
            cfgRow.Controls.Add(btnSaveProxy, 5, 0);

            var lblTip = new Label
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                Font = UiTheme.FontRegular(8.1F),
                ForeColor = UiTheme.TextSub,
                Text = "💡 任意 .exe 或快捷方式右键 →「右键菜单工具箱 → 🌐 走当前代理启动」，自动识别 10808 / 2080 / 7890 端口，不干扰 SSH。"
            };

            launcherRows.Controls.Add(headerRow, 0, 0);
            launcherRows.Controls.Add(btnFlow, 0, 1);
            launcherRows.Controls.Add(cfgRow, 0, 2);
            launcherRows.Controls.Add(lblTip, 0, 3);
            cardLauncher.Controls.Add(launcherRows);

            // =================================================================
            // 下方左右分栏：56% 资源下载中心 | 44% V2rayN 配置加密云同步
            // =================================================================
            var bottomSplit = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0),
                BackColor = UiTheme.Bg
            };
            bottomSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 56F));
            bottomSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 44F));
            bottomSplit.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

            // -----------------------------------------------------------------
            // 左卡：资源下载中心（Top 标题 + Bottom 固定下载按钮栏 + Fill 列表）
            // -----------------------------------------------------------------
            var cardRes = CreateCard(new Padding(0, 0, 5, 0));

            var resHeader = new TableLayoutPanel { Dock = DockStyle.Top, Height = 32, ColumnCount = 3, RowCount = 1, BackColor = UiTheme.CardBg };
            resHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            resHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            resHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            var lblResTitle = new Label
            {
                Dock = DockStyle.Fill,
                Font = UiTheme.FontBold(9.5F),
                ForeColor = UiTheme.Primary,
                TextAlign = ContentAlignment.MiddleLeft,
                Text = "📦 资源下载中心（多直链加速 · SHA256 校验）"
            };
            _btnResMirrors = UiTheme.CreateButton("⚙ 镜像/清单", 0, 0, 92, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnResMirrors.Margin = new Padding(4, 2, 4, 2);
            _btnResMirrors.Click += OnEditMirrors;

            _btnResRefresh = UiTheme.CreateButton("🔄 刷新", 0, 0, 68, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnResRefresh.Margin = new Padding(0, 2, 0, 2);
            _btnResRefresh.Click += (s, e) => RefreshAllState(true);

            resHeader.Controls.Add(lblResTitle, 0, 0);
            resHeader.Controls.Add(_btnResMirrors, 1, 0);
            resHeader.Controls.Add(_btnResRefresh, 2, 0);

            // 底部固定操作区（确保下载按钮在任何分辨率/DPI下都 100% 可见）
            var resFooter = new Panel { Dock = DockStyle.Bottom, Height = 82, Padding = new Padding(0, 6, 0, 0), BackColor = UiTheme.CardBg };

            _resBar = new SmoothProgressBar { Dock = DockStyle.Top, Height = 10, Value = 0 };
            _lblResStatus = new Label
            {
                Dock = DockStyle.Top,
                Height = 24,
                Font = UiTheme.FontRegular(8.2F),
                ForeColor = UiTheme.TextSub,
                TextAlign = ContentAlignment.MiddleLeft,
                Text = "选中上方组件后点击「⬇ 下载 / 更新」或「📁 本地 ZIP 安装」。"
            };

            var resBtnBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 36,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                Padding = new Padding(0, 2, 0, 0)
            };

            _btnResDownload = MakeFlowBtn("⬇ 下载 / 更新", 112, 30, UiTheme.Primary, Color.White, true);
            _btnResDownload.Click += (s, e) => OnDownloadSelected(null);

            _btnResLocalZip = MakeFlowBtn("📁 本地 ZIP", 94, 30, UiTheme.TealSoft, UiTheme.Teal, true);
            _btnResLocalZip.Click += OnInstallLocalZip;

            _btnResLaunch = MakeFlowBtn("▶ 运行", 68, 30, UiTheme.SuccessSoft, UiTheme.Success, true);
            _btnResLaunch.Click += OnLaunchSelectedResource;

            _btnResOpenDir = MakeFlowBtn("📂 目录", 68, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnResOpenDir.Click += OnOpenSelectedResourceDir;

            _btnResCancel = MakeFlowBtn("✕ 取消", 66, 30, UiTheme.DangerSoft, UiTheme.Danger, false);
            _btnResCancel.Enabled = false;
            _btnResCancel.Click += (s, e) => { try { if (_dlCts != null) _dlCts.Cancel(); } catch { } };

            resBtnBar.Controls.AddRange(new Control[] { _btnResDownload, _btnResLocalZip, _btnResLaunch, _btnResOpenDir, _btnResCancel });
            resFooter.Controls.Add(resBtnBar);
            resFooter.Controls.Add(_lblResStatus);
            resFooter.Controls.Add(_resBar);

            _resList = new DoubleBufferedListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                MultiSelect = false,
                Font = UiTheme.FontRegular(8.5F)
            };
            _resList.Columns.Add("组件名称", 210);
            _resList.Columns.Add("版本", 66);
            _resList.Columns.Add("状态", 104);
            _resList.Columns.Add("直链源", 88);
            _resList.DoubleClick += (s, e) => OnDownloadSelected(null);

            // WinForms Dock 顺序：Fill 最后添加（或在 Controls 集合最前）
            cardRes.Controls.Add(_resList);
            cardRes.Controls.Add(resFooter);
            cardRes.Controls.Add(resHeader);

            // -----------------------------------------------------------------
            // 右卡：V2rayN + SubProbe 配置加密云同步（TableLayoutPanel 自适应）
            // -----------------------------------------------------------------
            var cardSync = CreateCard(new Padding(5, 0, 0, 0));
            cardSync.AutoScroll = true;

            var syncTbl = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 3,
                RowCount = 10,
                BackColor = UiTheme.CardBg
            };
            syncTbl.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 82F));
            syncTbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            syncTbl.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 60F));

            var lblSyncTitle = new Label
            {
                Dock = DockStyle.Fill,
                Height = 26,
                Font = UiTheme.FontBold(9.5F),
                ForeColor = UiTheme.Purple,
                TextAlign = ContentAlignment.MiddleLeft,
                Text = "☁ 全工具箱 & V2rayN 统一加密云同步"
            };
            syncTbl.Controls.Add(lblSyncTitle, 0, 0);
            syncTbl.SetColumnSpan(lblSyncTitle, 3);

            var scopeFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 2) };
            _chkScopeToolbox  = new CheckBox { AutoSize = true, Checked = true, Text = "工具箱设置+多云商密钥", Margin = new Padding(0, 2, 8, 2) };
            _chkScopeAudit    = new CheckBox { AutoSize = true, Checked = true, Text = "SQLite密钥台账", Margin = new Padding(0, 2, 8, 2) };
            _chkScopeV2rayN   = new CheckBox { AutoSize = true, Checked = true, Text = "V2rayN", Margin = new Padding(0, 2, 8, 2) };
            _chkScopeSubProbe = new CheckBox { AutoSize = true, Checked = true, Text = "SubProbe", Margin = new Padding(0, 2, 0, 2) };
            scopeFlow.Controls.AddRange(new Control[] { _chkScopeToolbox, _chkScopeAudit, _chkScopeV2rayN, _chkScopeSubProbe });
            syncTbl.Controls.Add(scopeFlow, 0, 1);
            syncTbl.SetColumnSpan(scopeFlow, 3);

            syncTbl.Controls.Add(new Label { Dock = DockStyle.Fill, Text = "V2rayN 目录:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft }, 0, 2);
            _txtV2Dir = new TextBox { Dock = DockStyle.Fill, Text = _hubCfg.V2rayNDir, Margin = new Padding(0, 3, 4, 3) };
            var btnPickV2 = UiTheme.CreateButton("浏览", 0, 0, 54, 24, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnPickV2.Dock = DockStyle.Fill;
            btnPickV2.Margin = new Padding(0, 2, 0, 2);
            btnPickV2.Click += (s, e) =>
            {
                string d = FolderPicker.PickFolder("选择 V2rayN 根目录（包含 guiConfigs）");
                if (!string.IsNullOrEmpty(d)) _txtV2Dir.Text = d;
            };
            syncTbl.Controls.Add(_txtV2Dir, 1, 2);
            syncTbl.Controls.Add(btnPickV2, 2, 2);

            syncTbl.Controls.Add(new Label { Dock = DockStyle.Fill, Text = "同步渠道:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft }, 0, 3);
            _cboSyncChannel = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(0, 3, 0, 3) };
            _cboSyncChannel.Items.AddRange(new object[]
            {
                "S3 / Altare / R2（复用云端密钥）",
                "WebDAV（坚果云 / Alist / Nextcloud）",
                "本地 / OneDrive 加密包 (.enc)"
            });
            string sc = (_hubCfg.SyncChannel ?? "s3").ToLowerInvariant();
            _cboSyncChannel.SelectedIndex = sc == "webdav" ? 1 : (sc == "local" ? 2 : 0);
            _cboSyncChannel.SelectedIndexChanged += (s, e) => UpdateSyncChannelFields();
            syncTbl.Controls.Add(_cboSyncChannel, 1, 3);
            syncTbl.SetColumnSpan(_cboSyncChannel, 2);

            syncTbl.Controls.Add(new Label { Dock = DockStyle.Fill, Text = "目标地址:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft }, 0, 4);
            _txtSyncTarget = new TextBox { Dock = DockStyle.Fill, Margin = new Padding(0, 3, 0, 3) };
            syncTbl.Controls.Add(_txtSyncTarget, 1, 4);
            syncTbl.SetColumnSpan(_txtSyncTarget, 2);

            syncTbl.Controls.Add(new Label { Dock = DockStyle.Fill, Text = "WebDAV 凭据:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft }, 0, 5);
            var wdSplit = new TableLayoutPanel { Dock = DockStyle.Fill, Height = 28, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 2, 0, 2) };
            wdSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            wdSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            _txtWebDavUser = new TextBox { Dock = DockStyle.Fill, Text = _hubCfg.WebDavUser ?? "", Margin = new Padding(0, 0, 4, 0) };
            UiTheme.SetPlaceholder(_txtWebDavUser, "账号");
            _txtWebDavPass = new TextBox { Dock = DockStyle.Fill, UseSystemPasswordChar = true, Margin = new Padding(4, 0, 0, 0) };
            UiTheme.SetPlaceholder(_txtWebDavPass, "应用密码");
            wdSplit.Controls.Add(_txtWebDavUser, 0, 0);
            wdSplit.Controls.Add(_txtWebDavPass, 1, 0);
            syncTbl.Controls.Add(wdSplit, 1, 5);
            syncTbl.SetColumnSpan(wdSplit, 2);

            syncTbl.Controls.Add(new Label { Dock = DockStyle.Fill, Text = "加密口令:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft }, 0, 6);
            _txtSyncPwd = new TextBox { Dock = DockStyle.Fill, UseSystemPasswordChar = true, Margin = new Padding(0, 3, 0, 3) };
            UiTheme.SetPlaceholder(_txtSyncPwd, "PBKDF2-SHA256 加密全套配置与密钥");
            syncTbl.Controls.Add(_txtSyncPwd, 1, 6);
            syncTbl.SetColumnSpan(_txtSyncPwd, 2);

            _chkCloseV2OnRestore = new CheckBox
            {
                Dock = DockStyle.Fill,
                Height = 26,
                Checked = true,
                Text = "还原前自动关闭运行中的 V2rayN（防止库锁死）"
            };
            syncTbl.Controls.Add(_chkCloseV2OnRestore, 0, 7);
            syncTbl.SetColumnSpan(_chkCloseV2OnRestore, 3);

            var syncBtnSplit = new TableLayoutPanel { Dock = DockStyle.Fill, Height = 38, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 4, 0, 4) };
            syncBtnSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            syncBtnSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));

            _btnSyncPush = UiTheme.CreateButton("⬆ 无锁热备加密上传", 0, 0, 140, 32, UiTheme.Primary, Color.White, true);
            _btnSyncPush.Dock = DockStyle.Fill;
            _btnSyncPush.Margin = new Padding(0, 0, 4, 0);
            _btnSyncPush.Click += OnSyncPush;

            _btnSyncPull = UiTheme.CreateButton("⬇ 拉取解密安全还原", 0, 0, 140, 32, UiTheme.Success, Color.White, true);
            _btnSyncPull.Dock = DockStyle.Fill;
            _btnSyncPull.Margin = new Padding(4, 0, 0, 0);
            _btnSyncPull.Click += OnSyncPull;

            syncBtnSplit.Controls.Add(_btnSyncPush, 0, 0);
            syncBtnSplit.Controls.Add(_btnSyncPull, 1, 0);
            syncTbl.Controls.Add(syncBtnSplit, 0, 8);
            syncTbl.SetColumnSpan(syncBtnSplit, 3);

            _lblSyncStatus = new Label
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                MaximumSize = new Size(360, 0),
                Font = UiTheme.FontRegular(8.1F),
                ForeColor = UiTheme.TextSub,
                Padding = new Padding(0, 4, 0, 0),
                Text = "• SQLite 库均采用 VACUUM INTO 无锁热备；新电脑安装右键工具箱.exe后输口令即可一键还原全部配置与密钥。"
            };
            syncTbl.Controls.Add(_lblSyncStatus, 0, 9);
            syncTbl.SetColumnSpan(_lblSyncStatus, 3);

            cardSync.Controls.Add(syncTbl);

            bottomSplit.Controls.Add(cardRes, 0, 0);
            bottomSplit.Controls.Add(cardSync, 1, 0);

            rootLayout.Controls.Add(cardLauncher, 0, 0);
            rootLayout.Controls.Add(bottomSplit, 0, 1);
            Controls.Add(rootLayout);

            UpdateSyncChannelFields();
        }

        void UpdateSyncChannelFields()
        {
            int idx = _cboSyncChannel.SelectedIndex;
            if (idx == 0)
            {
                _txtSyncTarget.Text = V2rayNSyncEngine.DefaultS3Key;
                _txtSyncTarget.ReadOnly = true;
                _txtWebDavUser.Enabled = false;
                _txtWebDavPass.Enabled = false;
            }
            else if (idx == 1)
            {
                _txtSyncTarget.ReadOnly = false;
                _txtSyncTarget.Text = string.IsNullOrEmpty(_hubCfg.WebDavUrl) ? "https://dav.jianguoyun.com/dav/v2rayn_sync.enc" : _hubCfg.WebDavUrl;
                _txtWebDavUser.Enabled = true;
                _txtWebDavPass.Enabled = true;
            }
            else
            {
                _txtSyncTarget.ReadOnly = false;
                _txtSyncTarget.Text = _hubCfg.LocalSyncFile ?? "";
                _txtWebDavUser.Enabled = false;
                _txtWebDavPass.Enabled = false;
            }
        }

        void SaveHubInputs()
        {
            _hubCfg.ProxyMode = _cboProxyMode.SelectedIndex == 1 ? "manual" : "auto";
            _hubCfg.ManualProxy = _txtManualProxy.Text.Trim();
            _hubCfg.NoProxy = _txtNoProxy.Text.Trim();
            _hubCfg.V2rayNDir = _txtV2Dir.Text.Trim();
            int ch = _cboSyncChannel.SelectedIndex;
            _hubCfg.SyncChannel = ch == 1 ? "webdav" : (ch == 2 ? "local" : "s3");
            if (ch == 1)
            {
                _hubCfg.WebDavUrl = _txtSyncTarget.Text.Trim();
                _hubCfg.WebDavUser = _txtWebDavUser.Text.Trim();
            }
            else if (ch == 2)
            {
                _hubCfg.LocalSyncFile = _txtSyncTarget.Text.Trim();
            }
            _hubCfg.Save();
        }

        void SafeUi(Action act)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                if (InvokeRequired) BeginInvoke(act);
                else act();
            }
            catch { }
        }

        public void RefreshAllState(bool fetchRemoteManifest)
        {
            RefreshProxyAndSubProbeBadge();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var list = ResourceCenterEngine.LoadCatalog(_hubCfg, fetchRemoteManifest, msg =>
                {
                    SafeUi(() => _lblResStatus.Text = msg);
                });
                var installed = ResourceCenterEngine.LoadInstalledMap();
                SafeUi(() =>
                {
                    _catalog = list;
                    RenderResourceList(installed);
                });
            });
        }

        void RefreshProxyAndSubProbeBadge()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var proxy = ProxyLauncherEngine.DetectActiveProxy(_hubCfg);
                bool spAlive = ResourceCenterEngine.IsSubProbeAlive(_hubCfg);
                SafeUi(() =>
                {
                    _lblProxyStatus.Text = (proxy.Found ? "● " : "⚠ ") + proxy.DisplayText;
                    _lblProxyStatus.BackColor = proxy.Found ? UiTheme.SuccessSoft : UiTheme.WarningSoft;
                    _lblProxyStatus.ForeColor = proxy.Found ? UiTheme.Success : UiTheme.Warning;

                    _lblSubProbeBadge.Text = spAlive
                        ? string.Format("● SubProbe 运行中 (:{0})", _hubCfg.SubProbePort)
                        : "○ SubProbe 未运行";
                    _lblSubProbeBadge.BackColor = spAlive ? UiTheme.SuccessSoft : UiTheme.BtnNeutral;
                    _lblSubProbeBadge.ForeColor = spAlive ? UiTheme.Success : UiTheme.TextSub;
                });
            });
        }

        void RenderResourceList(Dictionary<string, InstalledRecord> installed)
        {
            _resList.BeginUpdate();
            _resList.Items.Clear();
            foreach (var pkg in _catalog)
            {
                string exe = ResourceCenterEngine.FindInstalledExe(pkg, _hubCfg);
                InstalledRecord rec;
                installed.TryGetValue(pkg.Id, out rec);
                string statusText = !string.IsNullOrEmpty(exe)
                    ? ("✔ 已安装" + (rec != null && !string.IsNullOrEmpty(rec.Version) ? (" " + rec.Version) : ""))
                    : "未安装";

                var urls = ResourceCenterEngine.ExpandMirrorUrls(pkg.Urls ?? new List<string>(), _hubCfg);
                string srcText = urls.Count > 0 ? (urls.Count + " 个可用源") : "需本地ZIP/配置";

                var lvi = new ListViewItem(pkg.Name) { Tag = pkg };
                lvi.SubItems.Add(pkg.Version ?? "-");
                lvi.SubItems.Add(statusText);
                lvi.SubItems.Add(srcText);
                if (!string.IsNullOrEmpty(exe)) lvi.ForeColor = UiTheme.Success;
                _resList.Items.Add(lvi);
            }
            if (_resList.Items.Count > 0) _resList.Items[0].Selected = true;
            _resList.EndUpdate();
        }

        ResourcePackageItem SelectedPkg()
        {
            return _resList.SelectedItems.Count > 0 ? (_resList.SelectedItems[0].Tag as ResourcePackageItem) : null;
        }

        void OnLaunchPreset(string appName, string detectedPath, bool isChromium, bool isOpenCode)
        {
            SaveHubInputs();
            string target = detectedPath;
            if (string.IsNullOrEmpty(target) || !File.Exists(target))
            {
                using (var ofd = new OpenFileDialog { Title = "未自动找到 " + appName + "，请手动选择主程序 (.exe)", Filter = "可执行程序 (*.exe;*.lnk)|*.exe;*.lnk|所有文件|*.*" })
                {
                    if (ofd.ShowDialog(FindForm()) != DialogResult.OK) return;
                    target = ofd.FileName;
                }
            }
            string msg;
            bool ok = ProxyLauncherEngine.LaunchWithProxy(target, _hubCfg, out msg, isChromium, isOpenCode);
            ModernDialog.Show(FindForm(), ok ? (appName + " 已代理启动") : "代理启动失败", msg, ok ? ModernDialogType.Success : ModernDialogType.Warning);
            RefreshProxyAndSubProbeBadge();
        }

        void OnLaunchAnyExe(object sender, EventArgs e)
        {
            SaveHubInputs();
            using (var ofd = new OpenFileDialog { Title = "选择要强制走当前代理启动的程序 (.exe / .lnk)", Filter = "程序或快捷方式 (*.exe;*.lnk)|*.exe;*.lnk|所有文件|*.*" })
            {
                if (ofd.ShowDialog(FindForm()) != DialogResult.OK) return;
                string msg;
                bool ok = ProxyLauncherEngine.LaunchWithProxy(ofd.FileName, _hubCfg, out msg);
                ModernDialog.Show(FindForm(), ok ? "代理启动成功" : "代理启动失败", msg, ok ? ModernDialogType.Success : ModernDialogType.Warning);
            }
        }

        void OnStartSubProbe(object sender, EventArgs e)
        {
            SaveHubInputs();
            string msg;
            bool ok = ResourceCenterEngine.StartSubProbe(_hubCfg, true, out msg);
            if (!ok)
                ModernDialog.Show(FindForm(), "SubProbe 启动提示", msg, ModernDialogType.Warning);
            ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(1200); RefreshProxyAndSubProbeBadge(); });
        }

        void OnOpenContextMenuManager(object sender, EventArgs e)
        {
            // 优先查资源中心已安装版，再兼容本机常见位置
            var pkg = _catalog.Find(x => string.Equals(x.Id, "context-menu-manager", StringComparison.OrdinalIgnoreCase));
            string exe = pkg != null ? ResourceCenterEngine.FindInstalledExe(pkg, _hubCfg) : "";
            if (string.IsNullOrEmpty(exe) && File.Exists(@"D:\wise\DIY右键菜单\右键管理.exe"))
                exe = @"D:\wise\DIY右键菜单\右键管理.exe";

            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe) ?? "", UseShellExecute = true });
                    return;
                }
                catch (Exception ex)
                {
                    ModernDialog.Show(FindForm(), "启动失败", ex.Message, ModernDialogType.Error);
                    return;
                }
            }

            if (pkg == null) return;
            var ask = MessageBox.Show(
                "尚未安装「Windows 右键管理 (ContextMenuManager · 仅 540 KB)」。\n\n是否立即通过资源下载中心多源加速下载到工具箱 modules 目录并打开？",
                "下载并打开系统右键管理", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (ask != DialogResult.Yes) return;

            // 选中该条目并触发下载
            for (int i = 0; i < _resList.Items.Count; i++)
            {
                var p = _resList.Items[i].Tag as ResourcePackageItem;
                if (p != null && string.Equals(p.Id, "context-menu-manager", StringComparison.OrdinalIgnoreCase))
                {
                    _resList.Items[i].Selected = true;
                    break;
                }
            }
            OnDownloadSelected(null);
        }

        void OnDownloadSelected(string localZipOverride)
        {
            var pkg = SelectedPkg();
            if (pkg == null) { ModernDialog.Show(FindForm(), "提示", "请先在列表中选择一个组件。", ModernDialogType.Info); return; }
            if (_dlCts != null) return;

            _dlCts = new CancellationTokenSource();
            var ct = _dlCts.Token;
            SetDownloadBusy(true);
            _resBar.Value = 2;
            _lblResStatus.Text = "准备安装 " + pkg.Name + " ...";

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    ResourceCenterEngine.DownloadAndInstallPackage(pkg, _hubCfg, localZipOverride, (pct, msg) =>
                    {
                        SafeUi(() =>
                        {
                            _resBar.Value = Math.Max(0, Math.Min(100, pct));
                            _lblResStatus.Text = msg;
                        });
                    }, ct);

                    var installed = ResourceCenterEngine.LoadInstalledMap();
                    SafeUi(() =>
                    {
                        SetDownloadBusy(false);
                        RenderResourceList(installed);
                        RefreshProxyAndSubProbeBadge();
                        ModernDialog.Show(FindForm(), "安装完成", pkg.Name + "\n已安装到：" + ResourceCenterEngine.GetInstallDir(pkg, _hubCfg), ModernDialogType.Success);
                    });
                }
                catch (OperationCanceledException)
                {
                    SafeUi(() => { SetDownloadBusy(false); _lblResStatus.Text = "已取消下载。"; _resBar.Value = 0; });
                }
                catch (Exception ex)
                {
                    SafeUi(() =>
                    {
                        SetDownloadBusy(false);
                        _lblResStatus.Text = "失败：" + ex.Message;
                        ModernDialog.Show(FindForm(), "下载/安装失败", ex.Message, ModernDialogType.Error);
                    });
                }
            });
        }

        void SetDownloadBusy(bool busy)
        {
            if (!busy && _dlCts != null) { try { _dlCts.Dispose(); } catch { } _dlCts = null; }
            _btnResDownload.Enabled = !busy;
            _btnResLocalZip.Enabled = !busy;
            _btnResRefresh.Enabled = !busy;
            _btnResCancel.Enabled = busy;
        }

        void OnInstallLocalZip(object sender, EventArgs e)
        {
            var pkg = SelectedPkg();
            if (pkg == null) { ModernDialog.Show(FindForm(), "提示", "请先选择一个组件再导入本地 ZIP。", ModernDialogType.Info); return; }
            using (var ofd = new OpenFileDialog { Title = "选择 " + pkg.Name + " 的压缩包 (.zip)", Filter = "ZIP 压缩包 (*.zip)|*.zip|所有文件|*.*" })
            {
                if (ofd.ShowDialog(FindForm()) == DialogResult.OK)
                    OnDownloadSelected(ofd.FileName);
            }
        }

        void OnLaunchSelectedResource(object sender, EventArgs e)
        {
            var pkg = SelectedPkg();
            if (pkg == null) return;
            if (pkg.Id == "subprobe")
            {
                OnStartSubProbe(sender, e);
                return;
            }
            string exe = ResourceCenterEngine.FindInstalledExe(pkg, _hubCfg);
            if (string.IsNullOrEmpty(exe))
            {
                ModernDialog.Show(FindForm(), "尚未安装", "请先下载或导入 " + pkg.Name, ModernDialogType.Warning);
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe) ?? "", UseShellExecute = true });
            }
            catch (Exception ex)
            {
                ModernDialog.Show(FindForm(), "运行失败", ex.Message, ModernDialogType.Error);
            }
        }

        void OnOpenSelectedResourceDir(object sender, EventArgs e)
        {
            var pkg = SelectedPkg();
            if (pkg == null) return;
            string dir = ResourceCenterEngine.GetInstallDir(pkg, _hubCfg);
            Directory.CreateDirectory(dir);
            try { Process.Start("explorer.exe", dir); } catch { }
        }

        void OnEditMirrors(object sender, EventArgs e)
        {
            using (var dlg = new Form
            {
                Text = "配置 SubProbe 下载直链、远程清单与 GitHub 镜像",
                ClientSize = new Size(580, 420),
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false
            })
            {
                UiTheme.ApplyFormBase(dlg);
                var l0 = new Label { Location = new Point(14, 12), Size = new Size(552, 20), Text = "SubProbe 压缩包直链（每行 1 个，支持 GitHub Release / CF R2 / Alist 直链）：", ForeColor = UiTheme.Primary, Font = UiTheme.FontBold(8.6F) };
                var t0 = new TextBox { Location = new Point(14, 34), Size = new Size(552, 72), Multiline = true, ScrollBars = ScrollBars.Vertical, Text = _hubCfg.SubProbeDirectUrl ?? "" };
                UiTheme.SetPlaceholder(t0, "例如：https://github.com/你的用户名/仓库/releases/download/v0.2.1/SubProbe-v0.2.1-win64.zip");

                var l1 = new Label { Location = new Point(14, 114), Size = new Size(552, 20), Text = "远程 manifest.json 备用清单直链（可选，每行 1 个）：", ForeColor = UiTheme.TextSub };
                var t1 = new TextBox { Location = new Point(14, 136), Size = new Size(552, 92), Multiline = true, ScrollBars = ScrollBars.Vertical, Text = string.Join(Environment.NewLine, (_hubCfg.ManifestUrls ?? new List<string>()).ToArray()) };

                var l2 = new Label { Location = new Point(14, 236), Size = new Size(552, 20), Text = "GitHub 下载加速前缀（每行 1 个，按顺序容错，空行=直连原链）：", ForeColor = UiTheme.TextSub };
                var t2 = new TextBox { Location = new Point(14, 258), Size = new Size(552, 100), Multiline = true, ScrollBars = ScrollBars.Vertical, Text = string.Join(Environment.NewLine, (_hubCfg.GithubMirrors ?? new List<string>()).ToArray()) };

                var btnOk = UiTheme.CreateButton("💾 保存并刷新", 442, 372, 124, 32, UiTheme.Primary, Color.White, true);
                btnOk.Click += (s2, e2) =>
                {
                    _hubCfg.SubProbeDirectUrl = (t0.Text ?? "").Trim();
                    var mfs = new List<string>();
                    foreach (string line in t1.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string u = line.Trim();
                        if (!string.IsNullOrEmpty(u)) mfs.Add(u);
                    }
                    var mirs = new List<string>();
                    foreach (string line in t2.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.None))
                        mirs.Add(line.Trim());
                    if (mirs.Count == 0) mirs.Add("");
                    _hubCfg.ManifestUrls = mfs;
                    _hubCfg.GithubMirrors = mirs;
                    _hubCfg.Save();
                    dlg.DialogResult = DialogResult.OK;
                    dlg.Close();
                };
                dlg.Controls.AddRange(new Control[] { l0, t0, l1, t1, l2, t2, btnOk });
                if (dlg.ShowDialog(FindForm()) == DialogResult.OK) RefreshAllState(true);
            }
        }

        SyncScopeOptions ReadSyncScope()
        {
            return new SyncScopeOptions
            {
                IncludeToolboxConfig = _chkScopeToolbox == null || _chkScopeToolbox.Checked,
                IncludeAuditDb = _chkScopeAudit == null || _chkScopeAudit.Checked,
                IncludeV2rayN = _chkScopeV2rayN == null || _chkScopeV2rayN.Checked,
                IncludeSubProbe = _chkScopeSubProbe == null || _chkScopeSubProbe.Checked
            };
        }

        void OnSyncPush(object sender, EventArgs e)
        {
            SaveHubInputs();
            string pwd = _txtSyncPwd.Text;
            string wdPass = _txtWebDavPass.Text;
            var scope = ReadSyncScope();
            var appCfg = _getAppConfig != null ? _getAppConfig() : AppConfig.LoadUnified();
            _btnSyncPush.Enabled = false;
            _btnSyncPull.Enabled = false;
            _lblSyncStatus.Text = "正在执行无锁快照、PBKDF2 加密并上传...";

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string msg;
                    V2rayNSyncEngine.PushBackup(appCfg, _hubCfg, pwd, wdPass, scope, out msg);
                    SafeUi(() =>
                    {
                        _btnSyncPush.Enabled = true;
                        _btnSyncPull.Enabled = true;
                        _lblSyncStatus.Text = "✅ " + msg;
                        ModernDialog.Show(FindForm(), "配置加密同步成功", msg, ModernDialogType.Success);
                    });
                }
                catch (Exception ex)
                {
                    SafeUi(() =>
                    {
                        _btnSyncPush.Enabled = true;
                        _btnSyncPull.Enabled = true;
                        _lblSyncStatus.Text = "❌ 备份失败：" + ex.Message;
                        ModernDialog.Show(FindForm(), "备份失败", ex.Message, ModernDialogType.Error);
                    });
                }
            });
        }

        void OnSyncPull(object sender, EventArgs e)
        {
            SaveHubInputs();
            string pwd = _txtSyncPwd.Text;
            string wdPass = _txtWebDavPass.Text;
            bool closeV2 = _chkCloseV2OnRestore.Checked;
            var scope = ReadSyncScope();
            var appCfg = _getAppConfig != null ? _getAppConfig() : AppConfig.LoadUnified();
            _btnSyncPush.Enabled = false;
            _btnSyncPull.Enabled = false;
            _lblSyncStatus.Text = "正在拉取密文、校验 MAC 并还原配置...";

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string msg;
                    V2rayNSyncEngine.PullAndRestore(appCfg, _hubCfg, pwd, wdPass, scope, closeV2, out msg);
                    SafeUi(() =>
                    {
                        _btnSyncPush.Enabled = true;
                        _btnSyncPull.Enabled = true;
                        _lblSyncStatus.Text = "✅ " + msg;
                        ModernDialog.Show(FindForm(), "配置还原成功", msg, ModernDialogType.Success);
                    });
                }
                catch (Exception ex)
                {
                    SafeUi(() =>
                    {
                        _btnSyncPush.Enabled = true;
                        _btnSyncPull.Enabled = true;
                        _lblSyncStatus.Text = "❌ 还原失败：" + ex.Message;
                        ModernDialog.Show(FindForm(), "还原失败", ex.Message, ModernDialogType.Error);
                    });
                }
            });
        }
    }
}
