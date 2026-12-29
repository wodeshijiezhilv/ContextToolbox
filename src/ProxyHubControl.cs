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

        // 中右：右键工具箱账号登录与配置加密云同步（复用 CloudSyncControl）
        CloudSyncControl _cloudSync;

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

            var btnLaunchAny = MakeFlowBtn("📂 选择 EXE 走代理", 144, 30, UiTheme.Primary, Color.White, true);
            btnLaunchAny.Click += OnLaunchAnyExe;

            var btnProxyApps = MakeFlowBtn("📋 代理程序清单…", 136, 30, UiTheme.TealSoft, UiTheme.Teal, true);
            btnProxyApps.Click += OnOpenProxyAppsManager;

            var btnStartSubProbe = MakeFlowBtn("⚡ 打开 SubProbe", 136, 30, UiTheme.Success, Color.White, true);
            btnStartSubProbe.Click += OnStartSubProbe;

            var btnStopSubProbe = MakeFlowBtn("■ 停用 SubProbe", 114, 30, UiTheme.DangerSoft, UiTheme.Danger, false);
            btnStopSubProbe.Click += (s, e) => { ResourceCenterEngine.StopSubProbeIfRunning(); RefreshProxyAndSubProbeBadge(); };

            var btnCtxMgr = MakeFlowBtn("🧹 右键管理", 98, 30, UiTheme.PurpleSoft, UiTheme.Purple, true);
            btnCtxMgr.Click += OnOpenContextMenuManager;

            var btnReDetect = MakeFlowBtn("🔄 重新探测", 94, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnReDetect.Click += (s, e) => RefreshProxyAndSubProbeBadge();

            btnFlow.Controls.AddRange(new Control[] { btnLaunchAny, btnProxyApps, btnStartSubProbe, btnStopSubProbe, btnCtxMgr, btnReDetect });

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
            // 右卡：右键工具箱账号登录与加密云同步（复用独立控件，支持顺带 V2rayN/SubProbe）
            // -----------------------------------------------------------------
            var cardSync = CreateCard(new Padding(5, 0, 0, 0));
            _cloudSync = new CloudSyncControl(_getAppConfig, () => RefreshAllState(false), true)
            {
                Dock = DockStyle.Fill
            };
            cardSync.Controls.Add(_cloudSync);

            bottomSplit.Controls.Add(cardRes, 0, 0);
            bottomSplit.Controls.Add(cardSync, 1, 0);

            rootLayout.Controls.Add(cardLauncher, 0, 0);
            rootLayout.Controls.Add(bottomSplit, 0, 1);
            Controls.Add(rootLayout);
        }

        public void RefreshSyncState()
        {
            SafeUi(() =>
            {
                if (_cloudSync != null) _cloudSync.RefreshState();
            });
        }

        void SaveHubInputs()
        {
            if (_cloudSync != null) _cloudSync.SaveInputs();
            _hubCfg = ProxyHubConfig.Load();
            _hubCfg.ProxyMode = _cboProxyMode.SelectedIndex == 1 ? "manual" : "auto";
            _hubCfg.ManualProxy = _txtManualProxy.Text.Trim();
            _hubCfg.NoProxy = _txtNoProxy.Text.Trim();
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
            RefreshSyncState();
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

        void OnOpenProxyAppsManager(object sender, EventArgs e)
        {
            SaveHubInputs();
            using (var dlg = new ProxyAppsManagerForm(_hubCfg))
            {
                dlg.ShowDialog(FindForm());
                _hubCfg = ProxyHubConfig.Load();
                RefreshProxyAndSubProbeBadge();
            }
        }

        void OnLaunchAnyExe(object sender, EventArgs e)
        {
            SaveHubInputs();
            using (var ofd = new OpenFileDialog { Title = "选择要强制走当前代理启动的程序 (.exe / .lnk)", Filter = "程序或快捷方式 (*.exe;*.lnk)|*.exe;*.lnk|所有文件|*.*" })
            {
                if (ofd.ShowDialog(FindForm()) != DialogResult.OK) return;
                string resolved = ProxyLauncherEngine.ResolveShortcutIfNeeded(ofd.FileName);
                // 自动将该程序登记到「代理程序清单」（若尚未存在），方便后续一键启动与跨机同步
                bool exists = _hubCfg.CustomApps.Exists(a => a != null && string.Equals(a.Path, resolved, StringComparison.OrdinalIgnoreCase));
                if (!exists && !string.IsNullOrEmpty(resolved))
                {
                    string nm = Path.GetFileNameWithoutExtension(resolved);
                    string low = nm.ToLowerInvariant();
                    _hubCfg.CustomApps.Add(new ProxyAppShortcut
                    {
                        Name = nm,
                        Path = resolved,
                        IsChromium = low.Contains("antigravity") || low.Contains("code") || low.Contains("cursor") || low.Contains("chrome") || low.Contains("edge") || low.Contains("electron"),
                        IsOpenCode = low.Contains("opencode")
                    });
                    _hubCfg.Save();
                }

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
    }

    // ---------------------------------------------------------------- 通用「代理程序清单」管理小面板
    internal class ProxyAppsManagerForm : Form
    {
        readonly ProxyHubConfig _hubCfg;
        DoubleBufferedListView _lv;
        Label _lblHint;

        public ProxyAppsManagerForm(ProxyHubConfig hubCfg)
        {
            _hubCfg = hubCfg ?? ProxyHubConfig.Load();
            EnsureSeededApps();
            BuildUi();
            RenderList();
        }

        void EnsureSeededApps()
        {
            if (_hubCfg.CustomApps == null) _hubCfg.CustomApps = new List<ProxyAppShortcut>();
            if (_hubCfg.CustomApps.Count > 0) return;
            var discovered = ProxyLauncherEngine.DiscoverCommonProxyApps();
            if (discovered.Count > 0)
            {
                _hubCfg.CustomApps.AddRange(discovered);
                _hubCfg.Save();
            }
        }

        void BuildUi()
        {
            UiTheme.ApplyFormBase(this);
            Text = "📋 代理程序清单（所有配置走代理的程序 · 双击行复制路径）";
            ClientSize = new Size(760, 440);
            MinimumSize = new Size(640, 380);
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;

            var lblTop = new Label
            {
                Location = new Point(14, 12),
                Size = new Size(732, 22),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.6F),
                ForeColor = UiTheme.TextSub,
                Text = "💡 集中管理所有需要走代理启动的程序（随加密云同步跨机带走）；双击任意一行即可直接复制完整程序路径。"
            };

            _lv = new DoubleBufferedListView
            {
                Location = new Point(14, 40),
                Size = new Size(732, 314),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            _lv.Columns.Add("程序名称", 136, HorizontalAlignment.Left);
            _lv.Columns.Add("可执行路径（双击复制）", 358, HorizontalAlignment.Left);
            _lv.Columns.Add("模式 / 参数", 142, HorizontalAlignment.Left);
            _lv.Columns.Add("状态", 74, HorizontalAlignment.Center);
            _lv.DoubleClick += (s, e) => CopySelectedPath();

            var menu = new ContextMenuStrip();
            menu.Items.Add("🚀 立即走代理启动", null, (s, e) => LaunchSelected());
            menu.Items.Add("📋 复制程序路径", null, (s, e) => CopySelectedPath());
            menu.Items.Add("📂 定位所在文件夹", null, (s, e) => OpenSelectedFolder());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("✏ 编辑条目…", null, (s, e) => EditSelected());
            menu.Items.Add("🗑 移除条目", null, (s, e) => RemoveSelected());
            _lv.ContextMenuStrip = menu;

            _lblHint = new Label
            {
                Location = new Point(14, 362),
                Size = new Size(732, 20),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.4F),
                ForeColor = UiTheme.Teal,
                Text = "提示：双击表格行可直接复制路径；点击下方按钮即可走代理启动或增删改。"
            };

            var btnLaunch = UiTheme.CreateButton("🚀 代理启动选中", 14, 390, 128, 34, UiTheme.Primary, Color.White, true);
            btnLaunch.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            btnLaunch.Click += (s, e) => LaunchSelected();

            var btnAdd = UiTheme.CreateButton("➕ 添加程序…", 150, 390, 108, 34, UiTheme.TealSoft, UiTheme.Teal, true);
            btnAdd.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            btnAdd.Click += (s, e) => AddOrEditApp(null);

            var btnEdit = UiTheme.CreateButton("✏ 编辑", 266, 390, 74, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnEdit.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            btnEdit.Click += (s, e) => EditSelected();

            var btnDel = UiTheme.CreateButton("🗑 删除", 348, 390, 74, 34, UiTheme.DangerSoft, UiTheme.Danger, false);
            btnDel.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            btnDel.Click += (s, e) => RemoveSelected();

            var btnCopy = UiTheme.CreateButton("📋 复制路径", 430, 390, 96, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnCopy.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            btnCopy.Click += (s, e) => CopySelectedPath();

            var btnScan = UiTheme.CreateButton("🔍 扫描常见工具", 534, 390, 120, 34, UiTheme.PrimarySoft, UiTheme.Primary, true);
            btnScan.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            btnScan.Click += (s, e) => ScanCommonApps();

            var btnClose = UiTheme.CreateButton("关闭", 664, 390, 82, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnClose.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            btnClose.Click += (s, e) => Close();

            Controls.AddRange(new Control[] { lblTop, _lv, _lblHint, btnLaunch, btnAdd, btnEdit, btnDel, btnCopy, btnScan, btnClose });
        }

        ProxyAppShortcut SelectedApp()
        {
            if (_lv.SelectedItems.Count == 0) return null;
            return _lv.SelectedItems[0].Tag as ProxyAppShortcut;
        }

        void RenderList()
        {
            string selPath = SelectedApp() != null ? (SelectedApp().Path ?? "") : "";
            _lv.BeginUpdate();
            _lv.Items.Clear();
            foreach (var app in _hubCfg.CustomApps)
            {
                if (app == null) continue;
                bool ok = !string.IsNullOrEmpty(app.Path) && File.Exists(app.Path);
                var tags = new List<string>();
                if (app.IsChromium) tags.Add("Chromium");
                if (app.IsOpenCode) tags.Add("OpenCode");
                if (!string.IsNullOrWhiteSpace(app.ExtraArgs)) tags.Add(app.ExtraArgs.Trim());
                string modeText = tags.Count > 0 ? string.Join(" · ", tags.ToArray()) : "标准环境变量";

                var li = new ListViewItem(string.IsNullOrEmpty(app.Name) ? Path.GetFileNameWithoutExtension(app.Path ?? "") : app.Name) { Tag = app };
                li.SubItems.Add(app.Path ?? "");
                li.SubItems.Add(modeText);
                li.SubItems.Add(ok ? "✔ 就绪" : "⚠ 缺失");
                li.ForeColor = ok ? UiTheme.TextMain : UiTheme.TextSub;
                if (!string.IsNullOrEmpty(selPath) && string.Equals(app.Path, selPath, StringComparison.OrdinalIgnoreCase))
                    li.Selected = true;
                _lv.Items.Add(li);
            }
            _lv.EndUpdate();
        }

        void CopySelectedPath()
        {
            var app = SelectedApp();
            if (app == null || string.IsNullOrEmpty(app.Path)) return;
            if (UiTheme.CopyTextSafe(app.Path))
            {
                _lblHint.ForeColor = UiTheme.Success;
                _lblHint.Text = "✔ 已复制程序路径：" + app.Path;
            }
        }

        void OpenSelectedFolder()
        {
            var app = SelectedApp();
            if (app == null || string.IsNullOrEmpty(app.Path)) return;
            try
            {
                if (File.Exists(app.Path)) Process.Start("explorer.exe", "/select,\"" + app.Path + "\"");
                else
                {
                    string d = Path.GetDirectoryName(app.Path);
                    if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) Process.Start("explorer.exe", "\"" + d + "\"");
                }
            }
            catch { }
        }

        void LaunchSelected()
        {
            var app = SelectedApp();
            if (app == null)
            {
                ModernDialog.Show(this, "提示", "请先选中一条要启动的程序。", ModernDialogType.Info);
                return;
            }
            string msg;
            bool ok = ProxyLauncherEngine.LaunchWithProxy(app.Path, _hubCfg, out msg, app.IsChromium, app.IsOpenCode, app.ExtraArgs);
            _lblHint.ForeColor = ok ? UiTheme.Success : UiTheme.Danger;
            _lblHint.Text = ok ? ("✔ 已代理启动：" + app.Name) : ("❌ 启动失败：" + msg);
            if (!ok) ModernDialog.Show(this, "代理启动失败", msg, ModernDialogType.Warning);
        }

        void EditSelected()
        {
            var app = SelectedApp();
            if (app == null) { ModernDialog.Show(this, "提示", "请先选中要编辑的程序。", ModernDialogType.Info); return; }
            AddOrEditApp(app);
        }

        void RemoveSelected()
        {
            var app = SelectedApp();
            if (app == null) return;
            if (MessageBox.Show("确定从代理程序清单中移除「" + app.Name + "」吗？（不会删除原程序文件）", "移除确认",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            _hubCfg.CustomApps.Remove(app);
            _hubCfg.Save();
            RenderList();
            _lblHint.ForeColor = UiTheme.TextSub;
            _lblHint.Text = "已移除：" + app.Name;
        }

        void ScanCommonApps()
        {
            var found = ProxyLauncherEngine.DiscoverCommonProxyApps();
            int added = 0;
            foreach (var f in found)
            {
                if (!_hubCfg.CustomApps.Exists(a => a != null && string.Equals(a.Path, f.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    _hubCfg.CustomApps.Add(f);
                    added++;
                }
            }
            if (added > 0) _hubCfg.Save();
            RenderList();
            _lblHint.ForeColor = added > 0 ? UiTheme.Success : UiTheme.TextSub;
            _lblHint.Text = added > 0
                ? string.Format("✔ 新扫描并加入 {0} 个本机程序。", added)
                : "未发现新的默认工具（可直接点「➕ 添加程序…」加入任意 EXE）。";
        }

        void AddOrEditApp(ProxyAppShortcut editing)
        {
            using (var dlg = new Form())
            {
                UiTheme.ApplyFormBase(dlg);
                dlg.Text = editing == null ? "➕ 添加走代理的程序" : ("✏ 编辑代理程序：" + editing.Name);
                dlg.ClientSize = new Size(520, 248);
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.StartPosition = FormStartPosition.CenterParent;

                var l1 = new Label { Location = new Point(16, 20), Size = new Size(80, 22), Text = "程序名称:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
                var txtName = new TextBox { Location = new Point(100, 18), Size = new Size(402, 24), Text = editing != null ? (editing.Name ?? "") : "" };

                var l2 = new Label { Location = new Point(16, 56), Size = new Size(80, 22), Text = "程序路径:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
                var txtPath = new TextBox { Location = new Point(100, 54), Size = new Size(326, 24), Text = editing != null ? (editing.Path ?? "") : "" };
                var btnPick = UiTheme.CreateButton("浏览...", 432, 53, 70, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);

                var l3 = new Label { Location = new Point(16, 92), Size = new Size(80, 22), Text = "附加参数:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
                var txtArgs = new TextBox { Location = new Point(100, 90), Size = new Size(402, 24), Text = editing != null ? (editing.ExtraArgs ?? "") : "" };
                UiTheme.SetPlaceholder(txtArgs, "可选：额外命令行启动参数");

                var chkChr = new CheckBox { Location = new Point(100, 128), Size = new Size(402, 22), Text = "Chromium / Electron 应用（自动附加 --proxy-server 参数）", Checked = editing != null && editing.IsChromium };
                var chkOc  = new CheckBox { Location = new Point(100, 156), Size = new Size(402, 22), Text = "OpenCode 应用（启动时自动同步 opencode service env）", Checked = editing != null && editing.IsOpenCode };

                btnPick.Click += (s, e) =>
                {
                    using (var ofd = new OpenFileDialog { Title = "选择可执行文件 (.exe / .lnk)", Filter = "程序或快捷方式 (*.exe;*.lnk)|*.exe;*.lnk|所有文件|*.*" })
                    {
                        if (ofd.ShowDialog(dlg) != DialogResult.OK) return;
                        string res = ProxyLauncherEngine.ResolveShortcutIfNeeded(ofd.FileName);
                        txtPath.Text = res;
                        if (string.IsNullOrWhiteSpace(txtName.Text))
                            txtName.Text = Path.GetFileNameWithoutExtension(res);
                        string low = Path.GetFileName(res).ToLowerInvariant();
                        chkChr.Checked = low.Contains("antigravity") || low.Contains("code") || low.Contains("cursor") || low.Contains("chrome") || low.Contains("edge") || low.Contains("electron");
                        chkOc.Checked = low.Contains("opencode");
                    }
                };

                var btnCancel = UiTheme.CreateButton("取消", 326, 198, 82, 32, UiTheme.BtnNeutral, UiTheme.TextMain, false);
                btnCancel.DialogResult = DialogResult.Cancel;
                var btnOk = UiTheme.CreateButton("💾 保存", 416, 198, 86, 32, UiTheme.Primary, Color.White, true);
                btnOk.Click += (s, e) =>
                {
                    string p = ProxyLauncherEngine.ResolveShortcutIfNeeded((txtPath.Text ?? "").Trim().Trim('"'));
                    if (string.IsNullOrEmpty(p))
                    {
                        ModernDialog.Show(dlg, "提示", "请先填写或浏览选择程序路径。", ModernDialogType.Warning);
                        return;
                    }
                    string nm = (txtName.Text ?? "").Trim();
                    if (string.IsNullOrEmpty(nm)) nm = Path.GetFileNameWithoutExtension(p);

                    if (editing == null)
                    {
                        _hubCfg.CustomApps.Add(new ProxyAppShortcut
                        {
                            Name = nm,
                            Path = p,
                            ExtraArgs = (txtArgs.Text ?? "").Trim(),
                            IsChromium = chkChr.Checked,
                            IsOpenCode = chkOc.Checked
                        });
                    }
                    else
                    {
                        editing.Name = nm;
                        editing.Path = p;
                        editing.ExtraArgs = (txtArgs.Text ?? "").Trim();
                        editing.IsChromium = chkChr.Checked;
                        editing.IsOpenCode = chkOc.Checked;
                    }
                    _hubCfg.Save();
                    dlg.DialogResult = DialogResult.OK;
                    dlg.Close();
                };

                dlg.Controls.AddRange(new Control[] { l1, txtName, l2, txtPath, btnPick, l3, txtArgs, chkChr, chkOc, btnCancel, btnOk });
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    RenderList();
                    _lblHint.ForeColor = UiTheme.Success;
                    _lblHint.Text = "✔ 代理程序清单已保存。";
                }
            }
        }
    }
}
