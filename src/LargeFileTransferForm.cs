// LargeFileTransferForm.cs
// 右键菜单工具箱 —「📦 设备直传与大文件分包」窗口
// 设计理念：A 机登录 + B 机登录同一云账号（Google Drive / OneDrive / S3）→ A 机一键发送 → B 机后台静默自动下载校验合并，全程零人工传链接/复制 JSON
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace ContextToolbox
{
    internal class LargeFileTransferForm : Form
    {
        AppConfig _appCfg;
        readonly string _initialFile;
        readonly int _initialTab;
        DeviceTransferConfig _devCfg;
        CancellationTokenSource _cts;
        readonly ManualResetEventSlim _pauseGate = new ManualResetEventSlim(true);
        System.Windows.Forms.Timer _liveTimer;

        TabControl _tabs;

        // Tab 0: 📤 发送到设备（云端自动直传）
        TextBox _txtDeviceName, _txtSendSrc, _txtSendLog;
        ComboBox _cboSendChannel, _cboTargetDevice, _cboSendDays, _cboSendMode;
        NumericUpDown _numSendVal;
        Label _lblSendValUnit, _lblSendPlanHint;
        CheckBox _chkSendMergeTail;
        Label _lblSendAuthHint, _lblSendStatus;
        SmoothProgressBar _barSend;
        Button _btnQuickChannelSetup, _btnRefreshDevices, _btnSendStart, _btnSendCancel, _btnSendPause, _btnCopyManifest;
        List<DeviceCardDto> _knownDevices = new List<DeviceCardDto>();
        readonly List<string> _sendChannelKeys = new List<string>();
        string _lastPublishedManifestJson;

        // Tab 1: 📥 云端收件箱（自动静默接收）
        CheckBox _chkAutoReceive, _chkDelCloudAfter, _chkPreferIdm, _chkDelPartsAfter;
        ComboBox _cboRecvThreads;
        TextBox _txtRecvDir;
        Label _lblInboxPollState, _lblRecvStatus;
        DoubleBufferedListView _lvInbox;
        SmoothProgressBar _barRecv;
        Button _btnRefreshInbox, _btnDownloadSelected, _btnDeleteCloudSelected, _btnRecvCancel, _btnRecvPause, _btnImportExternal;
        List<CloudInboxItem> _cloudItems = new List<CloudInboxItem>();
        string _lastInboxRenderSig = "";

        // Tab 2: 🔪 独立本地切片 / Telegram 大包
        TextBox _txtSplitSrc, _txtSplitOut;
        RadioButton _radByCount, _radBySize;
        NumericUpDown _numParts, _numChunkMb;
        CheckBox _chkMergeTail;
        Label _lblSplitPreview, _lblSplitStatus;
        SmoothProgressBar _barSplit;
        Button _btnStartSplit, _btnCancelSplit, _btnLocalMerge;

        public LargeFileTransferForm() : this(null, 0) { }

        public LargeFileTransferForm(string initialPath, int initialTab)
        {
            _appCfg = AppConfig.LoadUnified();
            _devCfg = DeviceTransferConfig.Load();
            _initialFile = initialPath;
            _initialTab = initialTab;
            InitializeUi();
        }

        void InitializeUi()
        {
            UiTheme.ApplyFormBase(this);
            Text = "📦 设备直传与大文件分包（同账号自动静默互传 · Google Drive / OneDrive / S3）";
            ClientSize = new Size(800, 624);
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(760, 580);
            AllowDrop = true;
            DragEnter += (s, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            DragDrop += OnFormDrop;
            FormClosing += (s, e) =>
            {
                if (_liveTimer != null) { try { _liveTimer.Stop(); _liveTimer.Dispose(); } catch { } }
                CancelRunning();
            };

            _tabs = new TabControl
            {
                Location = new Point(12, 12),
                Size = new Size(776, 600),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(9.2F)
            };

            var tabDesignSize = new Size(768, 572);
            var tabSend  = new TabPage(" 📤 发送到我的设备 ") { BackColor = UiTheme.Bg, Padding = new Padding(8), Size = tabDesignSize };
            var tabInbox = new TabPage(" 📥 云端收件箱（自动接收） ") { BackColor = UiTheme.Bg, Padding = new Padding(8), Size = tabDesignSize };
            var tabSplit = new TabPage(" 🔪 极速切片 / Telegram 大包 ") { BackColor = UiTheme.Bg, Padding = new Padding(8), Size = tabDesignSize };

            // 先挂载到窗体与 TabControl 再构建内部锚定控件，避免 TabPage 初始 200x100 导致裁切
            _tabs.TabPages.AddRange(new[] { tabSend, tabInbox, tabSplit });
            Controls.Add(_tabs);

            BuildSendTab(tabSend);
            BuildInboxTab(tabInbox);
            BuildSplitTab(tabSplit);

            _tabs.SelectedIndexChanged += (s, e) =>
            {
                if (_tabs.SelectedIndex == 0) RefreshDevicesAsync();
                else if (_tabs.SelectedIndex == 1) RefreshCloudInboxAsync();
            };

            if (_initialTab >= 0 && _initialTab < _tabs.TabPages.Count)
                _tabs.SelectedIndex = _initialTab;

            if (!string.IsNullOrEmpty(_initialFile) && File.Exists(_initialFile))
            {
                if (_initialFile.EndsWith(".tbmanifest.json", StringComparison.OrdinalIgnoreCase))
                {
                    _tabs.SelectedIndex = 1;
                    Shown += (s, e) => ImportAndReceiveExternalManifestFile(_initialFile);
                }
                else
                {
                    _txtSendSrc.Text = _initialFile;
                    _txtSplitSrc.Text = _initialFile;
                    _txtSplitOut.Text = Path.GetDirectoryName(_initialFile) ?? "";
                    UpdateSplitPreview();
                }
            }

            Shown += (s, e) =>
            {
                // 打开窗口时主动上报一次本机名片并拉取对端设备 / 收件箱状态
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { CloudDeviceInboxEngine.HeartbeatAllReadyChannels(_appCfg, ProxyHubConfig.Load(), _devCfg); } catch { }
                    SafeUi(() =>
                    {
                        RefreshDevicesAsync();
                        if (_tabs.SelectedIndex == 1) RefreshCloudInboxAsync();
                    });
                });
            };

            _liveTimer = new System.Windows.Forms.Timer { Interval = 2500 };
            _liveTimer.Tick += (s, e) =>
            {
                if (_tabs.SelectedIndex == 1) RefreshLocalLiveStatusView();
            };
            _liveTimer.Start();
        }

        void OnFormDrop(object sender, DragEventArgs e)
        {
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0 || !File.Exists(files[0])) return;
            string f = files[0];
            if (f.EndsWith(".tbmanifest.json", StringComparison.OrdinalIgnoreCase))
            {
                _tabs.SelectedIndex = 1;
                ImportAndReceiveExternalManifestFile(f);
            }
            else
            {
                _txtSendSrc.Text = f;
                _txtSplitSrc.Text = f;
                _txtSplitOut.Text = Path.GetDirectoryName(f) ?? "";
                UpdateSplitPreview();
            }
        }

        void CancelRunning()
        {
            try { _pauseGate.Set(); } catch { }
            if (_cts != null) { try { _cts.Cancel(); } catch { } }
        }

        void TogglePause(Button btn, Label statusLbl)
        {
            if (btn == null) return;
            if (_pauseGate.IsSet)
            {
                _pauseGate.Reset();
                btn.Text = "▶ 继续";
                if (statusLbl != null) statusLbl.Text = "⏸ 已暂停（点击「▶ 继续」恢复传输，点「中止」立即取消）";
            }
            else
            {
                _pauseGate.Set();
                btn.Text = "⏸ 暂停";
                if (statusLbl != null) statusLbl.Text = "▶ 已恢复传输...";
            }
        }

        void ResetPauseButtons()
        {
            try { _pauseGate.Set(); } catch { }
            if (_btnSendPause != null) { _btnSendPause.Enabled = false; _btnSendPause.Text = "⏸ 暂停"; }
            if (_btnRecvPause != null) { _btnRecvPause.Enabled = false; _btnRecvPause.Text = "⏸ 暂停"; }
        }

        void BeginPauseable(Button pauseBtn)
        {
            ResetPauseButtons();
            if (pauseBtn != null) pauseBtn.Enabled = true;
        }

        void EndPauseable(Button pauseBtn)
        {
            ResetPauseButtons();
            if (pauseBtn != null) pauseBtn.Enabled = false;
        }

        // =====================================================================
        // Tab 0: 📤 发送到我的设备（零人工干预直传）
        // =====================================================================
        void BuildSendTab(TabPage page)
        {
            var card = new Panel { Size = new Size(752, 556), Dock = DockStyle.Fill, BackColor = UiTheme.CardBg, Padding = new Padding(14) };
            page.Controls.Add(card);
            card.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card.ClientRectangle, UiTheme.CardBorder, 6);

            var lblH = new Label
            {
                Location = new Point(16, 12), Size = new Size(720, 24),
                Font = UiTheme.FontBold(10.4F), ForeColor = UiTheme.Primary,
                Text = "📤 同账号设备直传（A 机点发送 → B 机后台自动静默下载并校验合并，无需复制任何链接/JSON）"
            };

            // 本机设备名行
            var lMe = new Label { Location = new Point(16, 44), Size = new Size(84, 22), Text = "本机名称:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtDeviceName = new TextBox { Location = new Point(104, 42), Size = new Size(190, 24), Text = _devCfg.DeviceName ?? Environment.MachineName };
            var btnSaveName = UiTheme.CreateButton("保存名片", 300, 41, 78, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnSaveName.Click += (s, e) =>
            {
                string nm = (_txtDeviceName.Text ?? "").Trim();
                if (string.IsNullOrEmpty(nm)) return;
                _devCfg.DeviceName = nm;
                _devCfg.Save();
                _lblSendStatus.Text = "✔ 本机名片已更新为：" + nm + "，正在同步到云端...";
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { CloudDeviceInboxEngine.HeartbeatAllReadyChannels(_appCfg, ProxyHubConfig.Load(), _devCfg); } catch { }
                    SafeUi(() => _lblSendStatus.Text = "✔ 已向云端更新本机名片：" + nm);
                });
            };
            var lblMeId = new Label
            {
                Location = new Point(388, 44), Size = new Size(348, 22), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.3F), ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft,
                Text = "设备 ID：" + _devCfg.DeviceId + "（防自收隔离已启用）"
            };

            // 待发文件
            var lSrc = new Label { Location = new Point(16, 78), Size = new Size(84, 22), Text = "待发文件:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtSendSrc = new TextBox { Location = new Point(104, 76), Size = new Size(540, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            UiTheme.SetPlaceholder(_txtSendSrc, "可直接拖拽任意大文件到此窗口，或点右侧选择文件...");
            _txtSendSrc.TextChanged += (s, e) => UpdateSendStrategyUi();
            var bPick = UiTheme.CreateButton("选择文件...", 652, 75, 84, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            bPick.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            bPick.Click += (s, e) =>
            {
                using (var ofd = new OpenFileDialog { Title = "选择要直传到对端设备的文件" })
                    if (ofd.ShowDialog(this) == DialogResult.OK) _txtSendSrc.Text = ofd.FileName;
            };

            // 直传通道（动态展示已绑定的全部多套 WebDAV 服务商如 InfiniCLOUD / 坚果云，以及 Google Drive / OneDrive / S3）
            var lCh = new Label { Location = new Point(16, 112), Size = new Size(84, 22), Text = "直传通道:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboSendChannel = new ComboBox { Location = new Point(104, 110), Size = new Size(424, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, DropDownStyle = ComboBoxStyle.DropDownList };
            PopulateSendChannelCombo(_devCfg.DefaultChannel);
            _cboSendChannel.SelectedIndexChanged += (s, e) =>
            {
                RefreshSendChannelHint();
                RefreshDevicesAsync();
            };

            var lDays = new Label { Location = new Point(536, 112), Size = new Size(80, 22), Anchor = AnchorStyles.Top | AnchorStyles.Right, Text = "S3保留天数:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboSendDays = new ComboBox { Location = new Point(620, 110), Size = new Size(116, 24), Anchor = AnchorStyles.Top | AnchorStyles.Right, DropDownStyle = ComboBoxStyle.DropDownList };
            _cboSendDays.Items.AddRange(new object[] { "1 天", "3 天", "7 天", "30 天" });
            _cboSendDays.SelectedIndex = 2;

            // 发送目标设备行
            var lDev = new Label { Location = new Point(16, 146), Size = new Size(84, 22), Text = "发送目标:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboTargetDevice = new ComboBox { Location = new Point(104, 144), Size = new Size(512, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, DropDownStyle = ComboBoxStyle.DropDownList };
            _cboTargetDevice.Items.Add("🌐 我的其他所有已登录设备（推荐 · 谁在线谁自动收）");
            _cboTargetDevice.SelectedIndex = 0;

            _btnRefreshDevices = UiTheme.CreateButton("🔄 刷新设备", 624, 143, 112, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnRefreshDevices.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnRefreshDevices.Click += (s, e) => RefreshDevicesAsync();

            // 账号状态提示条
            _lblSendAuthHint = new Label
            {
                Location = new Point(16, 180), Size = new Size(596, 28),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.5F), BackColor = Color.FromArgb(245, 247, 250),
                Padding = new Padding(8, 6, 8, 4), AutoEllipsis = true
            };
            _btnQuickChannelSetup = UiTheme.CreateButton("🔑 绑定 / 配置", 620, 179, 116, 28, UiTheme.PrimarySoft, UiTheme.Primary, true);
            _btnQuickChannelSetup.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnQuickChannelSetup.Click += OnQuickChannelSetupClick;

            // 智能直传 / 大文件切片策略（默认：智能自动，≤100MB 直传不切片）
            var lMode = new Label { Location = new Point(16, 218), Size = new Size(84, 22), Text = "分包策略:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboSendMode = new ComboBox { Location = new Point(104, 216), Size = new Size(248, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboSendMode.Items.AddRange(new object[]
            {
                "✨ 智能自动（≤阈值直传不切片 · 推荐）",
                "🔪 强制均分为固定份数 (N 份)",
                "🔪 强制按单包上限切片 (MB / 包)"
            });
            string initMode = (_devCfg.SendSplitMode ?? "auto").ToLowerInvariant();
            _cboSendMode.SelectedIndex = initMode == "count" ? 1 : (initMode == "size" ? 2 : 0);
            _numSendVal = new NumericUpDown { Location = new Point(360, 216), Size = new Size(74, 24), Minimum = 1, Maximum = 4096, Value = initMode == "count" ? _devCfg.SplitParts : (initMode == "size" ? _devCfg.MaxChunkMb : _devCfg.SmallFileNoSplitMb) };
            _lblSendValUnit = new Label { Location = new Point(440, 218), Size = new Size(134, 22), ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft, Text = "MB 以下不切片" };
            _chkSendMergeTail = new CheckBox { Location = new Point(578, 217), Size = new Size(158, 22), Anchor = AnchorStyles.Top | AnchorStyles.Right, Checked = _devCfg.MergeSmallTail, Text = "小尾包(<35%)并包" };

            _cboSendMode.SelectedIndexChanged += (s, e) =>
            {
                if (_cboSendMode.SelectedIndex == 0)
                {
                    _numSendVal.Minimum = 1; _numSendVal.Maximum = 4096;
                    _numSendVal.Value = Math.Max(1, Math.Min(4096, _devCfg.SmallFileNoSplitMb));
                }
                else if (_cboSendMode.SelectedIndex == 1)
                {
                    _numSendVal.Minimum = 2; _numSendVal.Maximum = 200;
                    _numSendVal.Value = Math.Max(2, Math.Min(200, _devCfg.SplitParts));
                }
                else
                {
                    _numSendVal.Minimum = 10; _numSendVal.Maximum = 4096;
                    _numSendVal.Value = Math.Max(10, Math.Min(4096, _devCfg.MaxChunkMb));
                }
                UpdateSendStrategyUi();
            };
            _numSendVal.ValueChanged += (s, e) => UpdateSendStrategyUi();
            _chkSendMergeTail.CheckedChanged += (s, e) => UpdateSendStrategyUi();

            _lblSendPlanHint = new Label
            {
                Location = new Point(16, 246), Size = new Size(720, 22), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.3F), ForeColor = UiTheme.Teal, TextAlign = ContentAlignment.MiddleLeft,
                Text = "⚡ 智能规则：≤ 100 MB 小文件原样直传不切片；超过阈值的大文件自动零压缩分包并发传输。"
            };

            // 传输进度日志（取代晦涩的只读 JSON 大框）
            _txtSendLog = new TextBox
            {
                Location = new Point(16, 272), Size = new Size(720, 148), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                Font = new Font("Consolas", 8.6F), BackColor = Color.FromArgb(248, 250, 252), ForeColor = UiTheme.TextMain,
                Text = string.Format(
                       "▶ 使用方法与通道差异：\r\n" +
                       "  1. 通道选择：Google Drive / OneDrive API（跨网自动直传）· WebDAV（坚果云/InfiniCLOUD，免 OAuth 零域名）· 本地 OneDrive 同步盘（免翻墙）· S3 桶；\r\n" +
                       "  2. 确保 A 机与 B 机在「设置 → 🔑 配置同步与账号」配置了同一通道，选文件后点「🚀 立即发送到对方设备」；\r\n" +
                       "  3. 对端后台守护将在 15 秒内自动静默下载并校验合并到收件箱（本机默认收件箱：{0}），全程免人工粘贴链接！",
                       _devCfg.InboxDir)
            };

            _barSend = new SmoothProgressBar { Location = new Point(16, 432), Size = new Size(720, 16), Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
            _lblSendStatus = new Label
            {
                Location = new Point(16, 454), Size = new Size(720, 22), Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                ForeColor = UiTheme.TextSub, Text = "就绪 — 选择文件后一键直传到对端设备。"
            };

            _btnSendStart = UiTheme.CreateButton("🚀 立即发送到对方设备", 16, 488, 214, 38, UiTheme.Primary, Color.White, true);
            _btnSendStart.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnSendStart.Click += OnSendUploadClick;

            _btnSendCancel = UiTheme.CreateButton("中止", 238, 488, 76, 38, UiTheme.DangerSoft, UiTheme.Danger, false);
            _btnSendCancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnSendCancel.Enabled = false;
            _btnSendCancel.Click += (s, e) => CancelRunning();

            _btnSendPause = UiTheme.CreateButton("⏸ 暂停", 322, 488, 76, 38, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnSendPause.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnSendPause.Enabled = false;
            _btnSendPause.Click += (s, e) => TogglePause(_btnSendPause, _lblSendStatus);

            _btnCopyManifest = UiTheme.CreateButton("📋 复制分享文本发给朋友", 522, 488, 214, 38, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnCopyManifest.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            _btnCopyManifest.Enabled = false;
            _btnCopyManifest.Click += (s, e) =>
            {
                if (string.IsNullOrEmpty(_lastPublishedManifestJson)) return;
                string shareText;
                try
                {
                    var parsed = ChunkStreamEngine.ParseManifestJson(_lastPublishedManifestJson);
                    shareText = TransferShareText.EncodeManifest(parsed);
                }
                catch { shareText = _lastPublishedManifestJson; }
                if (UiTheme.CopyTextSafe(shareText))
                    _lblSendStatus.Text = "✔ 已复制免登录分享文本（CTB-SHARE1）到剪贴板：直接发给未登录同账号的朋友，对方粘贴导入即可下载。S3 预签名直链天然免登录；其他通道如需授权，对方登录发送方账号后亦可接收。";
            };

            card.Controls.AddRange(new Control[]
            {
                lblH, lMe, _txtDeviceName, btnSaveName, lblMeId,
                lSrc, _txtSendSrc, bPick,
                lCh, _cboSendChannel, lDays, _cboSendDays,
                lDev, _cboTargetDevice, _btnRefreshDevices,
                _lblSendAuthHint, _btnQuickChannelSetup,
                lMode, _cboSendMode, _numSendVal, _lblSendValUnit, _chkSendMergeTail,
                _lblSendPlanHint, _txtSendLog, _barSend, _lblSendStatus,
                _btnSendStart, _btnSendCancel, _btnSendPause, _btnCopyManifest
            });
            RefreshSendChannelHint();
            UpdateSendStrategyUi();
        }

        void UpdateSendStrategyUi()
        {
            if (_cboSendMode == null || _lblSendValUnit == null || _lblSendPlanHint == null) return;
            int modeIdx = _cboSendMode.SelectedIndex;
            int val = (int)_numSendVal.Value;
            if (modeIdx == 0)
            {
                _lblSendValUnit.Text = "MB 以下不切片";
                _chkSendMergeTail.Visible = false;
            }
            else if (modeIdx == 1)
            {
                _lblSendValUnit.Text = "份（固定均分）";
                _chkSendMergeTail.Visible = false;
            }
            else
            {
                _lblSendValUnit.Text = "MB / 包上限";
                _chkSendMergeTail.Visible = true;
            }

            string f = (_txtSendSrc != null ? _txtSendSrc.Text : "").Trim().Trim('"');
            if (!string.IsNullOrEmpty(f) && File.Exists(f))
            {
                long sz = new FileInfo(f).Length;
                if (modeIdx == 0)
                {
                    long thr = (long)val * 1024L * 1024L;
                    if (sz <= thr)
                    {
                        _lblSendPlanHint.ForeColor = UiTheme.Success;
                        _lblSendPlanHint.Text = string.Format("⚡ 智能判定：{0} ({1}) ≤ {2} MB → 原文件直接直传（不切片、零本地拷贝）！", Path.GetFileName(f), FormatUtil.FormatBytes(sz), val);
                    }
                    else
                    {
                        int autoParts = ComputeAutoPartCount(sz);
                        _lblSendPlanHint.ForeColor = UiTheme.Primary;
                        _lblSendPlanHint.Text = string.Format("📦 智能判定：{0} ({1}) > {2} MB → 将自动零压缩切为 {3} 份（约 {4}/卷）并发直传！",
                            Path.GetFileName(f), FormatUtil.FormatBytes(sz), val, autoParts, FormatUtil.FormatBytes((sz + autoParts - 1) / autoParts));
                    }
                }
                else if (modeIdx == 1)
                {
                    _lblSendPlanHint.ForeColor = UiTheme.Primary;
                    _lblSendPlanHint.Text = string.Format("🔪 强制均分：{0} ({1}) → 将切为 {2} 份（约 {3}/卷）上传。", Path.GetFileName(f), FormatUtil.FormatBytes(sz), val, FormatUtil.FormatBytes((sz + val - 1) / val));
                }
                else
                {
                    var parts = ChunkStreamEngine.ComputeSplitSizes(sz, false, 10, (long)val * 1024L * 1024L, _chkSendMergeTail.Checked);
                    _lblSendPlanHint.ForeColor = UiTheme.Primary;
                    _lblSendPlanHint.Text = string.Format("🔪 按单包上限：{0} ({1}) → 预计切为 {2} 份（每卷 ≤ {3} MB）。", Path.GetFileName(f), FormatUtil.FormatBytes(sz), parts.Count, val);
                }
            }
            else
            {
                _lblSendPlanHint.ForeColor = UiTheme.Teal;
                _lblSendPlanHint.Text = modeIdx == 0
                    ? string.Format("⚡ 智能规则：≤ {0} MB 小文件原样直传不切片（类似蓝奏云阈值）；超过 {0} MB 自动分包（2~10 份）加速传输。", val)
                    : (modeIdx == 1 ? string.Format("🔪 强制将待发文件均分为 {0} 份上传。", val) : string.Format("🔪 强制按单卷上限 {0} MB 切片上传。", val));
            }
        }

        static int ComputeAutoPartCount(long fileSizeBytes)
        {
            const long mb = 1024L * 1024L;
            if (fileSizeBytes <= 300 * mb) return 2;
            if (fileSizeBytes <= 800 * mb) return 4;
            if (fileSizeBytes <= 2048 * mb) return 6;
            if (fileSizeBytes <= 6144 * mb) return 10;
            return (int)Math.Min(50, Math.Max(10, (fileSizeBytes + 600 * mb - 1) / (600 * mb)));
        }

        void PopulateSendChannelCombo(string preferredKey)
        {
            _sendChannelKeys.Clear();
            _cboSendChannel.Items.Clear();

            _sendChannelKeys.Add("gdrive");
            _cboSendChannel.Items.Add("Google Drive 云端收件箱（同账号自动直传 · 支持免域名直连）");

            _sendChannelKeys.Add("onedrive");
            _cboSendChannel.Items.Add("OneDrive API 云端收件箱（免翻墙自动直传 · 支持免域名直连）");

            var wdReady = CloudAccountStore.GetConfiguredWebDavProfiles(ProxyHubConfig.Load());
            if (wdReady.Count > 0)
            {
                foreach (var wp in wdReady)
                {
                    var pre = WebDavPresets.Get(wp.Id);
                    string tag = wp.Id == "infinicloud" ? "20GB+ 免月流限 · 大文件推荐" : (wp.Id == "jianguoyun" ? "国内极速 · 注意月流量上限" : "零 OAuth 自动直传");
                    _sendChannelKeys.Add("webdav:" + wp.Id);
                    _cboSendChannel.Items.Add(string.Format("WebDAV · {0}（{1}）", pre.ShortName, tag));
                }
            }
            else
            {
                _sendChannelKeys.Add("webdav");
                _cboSendChannel.Items.Add("WebDAV 云端收件箱（InfiniCLOUD / 坚果云 / Alist · 零 OAuth）");
            }

            _sendChannelKeys.Add("s3");
            _cboSendChannel.Items.Add("S3 对象存储收件箱（Altare / R2 / 甲骨文 · 零 OAuth）");

            _sendChannelKeys.Add("onedrive_local");
            _cboSendChannel.Items.Add("OneDrive 本地同步文件夹（桌面同步盘免登录）");

            string dc = (preferredKey ?? _devCfg.DefaultChannel ?? "").ToLowerInvariant();
            var gd = CloudAccountStore.GetProfile("gdrive");
            var od = CloudAccountStore.GetProfile("onedrive");
            bool gdBound = gd != null && gd.IsBound;
            bool odBound = od != null && od.IsBound;

            if ((string.IsNullOrEmpty(dc) || dc == "onedrive_local") && (gdBound || odBound || wdReady.Count > 0))
            {
                if (gdBound) dc = "gdrive";
                else if (odBound) dc = "onedrive";
                else
                {
                    // 若同时配了 InfiniCLOUD 和坚果云，大文件直传优先默认选 InfiniCLOUD 保护坚果云 1GB 月流量
                    var inf = wdReady.Find(p => p.Id == "infinicloud");
                    dc = "webdav:" + (inf != null ? inf.Id : wdReady[0].Id);
                }
            }
            else if (dc == "webdav" && wdReady.Count > 0)
            {
                var inf = wdReady.Find(p => p.Id == "infinicloud");
                dc = "webdav:" + (inf != null ? inf.Id : wdReady[0].Id);
            }

            int pickIdx = 0;
            for (int i = 0; i < _sendChannelKeys.Count; i++)
            {
                if (string.Equals(_sendChannelKeys[i], dc, StringComparison.OrdinalIgnoreCase))
                {
                    pickIdx = i;
                    break;
                }
            }
            _cboSendChannel.SelectedIndex = pickIdx;
        }

        string SelectedSendChannelKey()
        {
            int idx = _cboSendChannel != null ? _cboSendChannel.SelectedIndex : 0;
            if (idx >= 0 && idx < _sendChannelKeys.Count) return _sendChannelKeys[idx];
            return "gdrive";
        }

        void RefreshSendChannelHint()
        {
            if (_lblSendAuthHint == null) return;
            string ch = SelectedSendChannelKey();
            if (ch == "gdrive" || ch == "onedrive")
            {
                var prof = CloudAccountStore.GetProfile(ch);
                string label = CloudAuthClient.GetProviderLabel(ch);
                if (prof != null && prof.IsBound)
                {
                    _lblSendAuthHint.ForeColor = UiTheme.Success;
                    _lblSendAuthHint.BackColor = UiTheme.SuccessSoft;
                    _lblSendAuthHint.Text = string.Format("✔ {0} 已登录：{1}（对端登录同账号即可自动静默接收）", label, prof.AccountLabel ?? "已绑定");
                    _btnQuickChannelSetup.Text = "🔄 切换账号";
                }
                else
                {
                    _lblSendAuthHint.ForeColor = UiTheme.Warning;
                    _lblSendAuthHint.BackColor = UiTheme.WarningSoft;
                    _lblSendAuthHint.Text = string.Format("⚠ 尚未登录 {0}，请点右侧「🔑 登录绑定」连接账号", label);
                    _btnQuickChannelSetup.Text = "🔑 去登录绑定";
                }
            }
            else if (CloudDeviceInboxEngine.IsWebDavChannel(ch))
            {
                string wdDir, wdU, wdP;
                bool ok = CloudDeviceInboxEngine.TryGetWebDavConfig(ProxyHubConfig.Load(), ch, out wdDir, out wdU, out wdP);
                _lblSendAuthHint.ForeColor = ok ? UiTheme.Success : UiTheme.Warning;
                _lblSendAuthHint.BackColor = ok ? UiTheme.SuccessSoft : UiTheme.WarningSoft;
                _lblSendAuthHint.Text = ok
                    ? string.Format("✔ {0} 已就绪：{1}（AB 机同配置即全自动静默互传）", CloudDeviceInboxEngine.GetChannelDisplayName(ch), wdDir)
                    : "⚠ 尚未配置 WebDAV，请点右侧在「🔑 账号与云同步」里填写地址、账号与应用密码";
                _btnQuickChannelSetup.Text = "⚙ 管理 WebDAV";
            }
            else if (ch == "s3")
            {
                bool ok = _appCfg != null && _appCfg.HasCloudCredentials();
                _lblSendAuthHint.ForeColor = ok ? UiTheme.Success : UiTheme.Warning;
                _lblSendAuthHint.BackColor = ok ? UiTheme.SuccessSoft : UiTheme.WarningSoft;
                _lblSendAuthHint.Text = ok
                    ? string.Format("✔ S3 已就绪：{0}（桶：{1}，对端配同一桶即自动接收）", _appCfg.ProviderShortName, _appCfg.Bucket)
                    : "⚠ 尚未填写 S3 密钥，请点右侧配置";
                _btnQuickChannelSetup.Text = "⚙ 配置 S3";
            }
            else
            {
                bool ok = !string.IsNullOrEmpty(_devCfg.OneDriveInboxDir);
                _lblSendAuthHint.ForeColor = ok ? UiTheme.Teal : UiTheme.Warning;
                _lblSendAuthHint.BackColor = ok ? UiTheme.TealSoft : UiTheme.WarningSoft;
                _lblSendAuthHint.Text = ok
                    ? ("📁 桌面 OneDrive 同步目录：" + _devCfg.OneDriveInboxDir + "（已隔离本机，不自收）")
                    : "⚠ 未检测到 OneDrive 本地同步目录，请点右侧指定";
                _btnQuickChannelSetup.Text = "📂 选同步目录";
            }
        }

        void RefreshDevicesAsync()
        {
            string ch = SelectedSendChannelKey();
            _btnRefreshDevices.Enabled = false;
            var appCfg = _appCfg;
            var hubCfg = ProxyHubConfig.Load();
            var devCfg = _devCfg;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                var others = new List<DeviceCardDto>();
                try
                {
                    try { CloudDeviceInboxEngine.HeartbeatDevice(ch, appCfg, hubCfg, devCfg); } catch { }
                    var all = CloudDeviceInboxEngine.ListKnownDevices(ch, appCfg, hubCfg, devCfg);
                    foreach (var d in all)
                    {
                        if (d == null || string.IsNullOrEmpty(d.DeviceId)) continue;
                        if (string.Equals(d.DeviceId, devCfg.DeviceId, StringComparison.OrdinalIgnoreCase)) continue;
                        others.Add(d);
                    }
                }
                catch { }

                SafeUi(() =>
                {
                    _btnRefreshDevices.Enabled = true;
                    _knownDevices = others;
                    _cboTargetDevice.Items.Clear();
                    _cboTargetDevice.Items.Add("🌐 我的其他所有已登录设备（推荐 · 谁在线谁自动收）");
                    foreach (var d in others)
                    {
                        string seen = FormatFriendlySeen(d.LastSeenUtc);
                        _cboTargetDevice.Items.Add(string.Format("💻 {0}  [{1}]  ({2})", d.DeviceName ?? d.DeviceId, d.DeviceId, seen));
                    }
                    _cboTargetDevice.SelectedIndex = 0;
                });
            });
        }

        static string FormatFriendlySeen(string utcIso)
        {
            DateTime dt;
            if (!DateTime.TryParse(utcIso, null, System.Globalization.DateTimeStyles.RoundtripKind, out dt))
                return "已登记";
            var span = DateTime.UtcNow - dt.ToUniversalTime();
            if (span.TotalMinutes < 5) return "刚刚在线";
            if (span.TotalMinutes < 60) return ((int)span.TotalMinutes) + " 分钟前在线";
            if (span.TotalHours < 24) return ((int)span.TotalHours) + " 小时前在线";
            return dt.ToLocalTime().ToString("MM-dd HH:mm");
        }

        void OnQuickChannelSetupClick(object sender, EventArgs e)
        {
            string ch = SelectedSendChannelKey();
            if (ch == "onedrive_local")
            {
                string picked = FolderPicker.PickFolder("选择本地 OneDrive 同步目录中的设备收件箱文件夹");
                if (!string.IsNullOrEmpty(picked))
                {
                    _devCfg.OneDriveInboxDir = picked;
                    _devCfg.Save();
                    RefreshSendChannelHint();
                    RefreshDevicesAsync();
                }
                return;
            }
            int tab = (ch == "s3") ? 3 : 5;
            using (var sf = new SettingsForm(_appCfg, tab)) sf.ShowDialog(this);
            _appCfg = AppConfig.LoadUnified();
            PopulateSendChannelCombo(ch);
            RefreshSendChannelHint();
            RefreshDevicesAsync();
        }

        void AppendSendLog(string line)
        {
            string entry = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + line;
            SafeUi(() =>
            {
                if (_txtSendLog.TextLength > 0) _txtSendLog.AppendText("\r\n");
                _txtSendLog.AppendText(entry);
            });
        }

        void OnSendUploadClick(object sender, EventArgs e)
        {
            string src = (_txtSendSrc.Text ?? "").Trim().Trim('"');
            if (string.IsNullOrEmpty(src) || !File.Exists(src))
            {
                ModernDialog.Show(this, "提示", "请先选择或拖入要发送的文件。", ModernDialogType.Warning);
                return;
            }

            string ch = SelectedSendChannelKey();
            if (ch == "gdrive" || ch == "onedrive")
            {
                var p = CloudAccountStore.GetProfile(ch);
                if (p == null || !p.IsBound)
                {
                    ModernDialog.Show(this, "请先登录云端账号", "当前未绑定 " + CloudAuthClient.GetProviderLabel(ch) + " 账号，请点击「🔑 去登录绑定」完成登录后再发送。", ModernDialogType.Warning);
                    return;
                }
            }

            string devName = (_txtDeviceName.Text ?? "").Trim();
            if (!string.IsNullOrEmpty(devName)) _devCfg.DeviceName = devName;

            int[] dayVals = { 1, 3, 7, 30 };
            int days = dayVals[Math.Max(0, Math.Min(3, _cboSendDays.SelectedIndex))];
            int modeIdx = _cboSendMode.SelectedIndex; // 0=auto, 1=count, 2=size
            int val = (int)_numSendVal.Value;
            bool mergeTail = _chkSendMergeTail.Checked;

            string targetId = "ALL";
            string targetName = "全部已登录设备";
            if (_cboTargetDevice.SelectedIndex > 0 && _cboTargetDevice.SelectedIndex - 1 < _knownDevices.Count)
            {
                var td = _knownDevices[_cboTargetDevice.SelectedIndex - 1];
                targetId = td.DeviceId;
                targetName = td.DeviceName ?? td.DeviceId;
            }

            _devCfg.DefaultChannel = ch;
            _devCfg.SendSplitMode = modeIdx == 1 ? "count" : (modeIdx == 2 ? "size" : "auto");
            if (modeIdx == 0) _devCfg.SmallFileNoSplitMb = val;
            else if (modeIdx == 1) _devCfg.SplitParts = val;
            else _devCfg.MaxChunkMb = val;
            _devCfg.MergeSmallTail = mergeTail;
            _devCfg.Save();

            CancelRunning();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            var hubCfg = ProxyHubConfig.Load();
            var appCfg = _appCfg;
            var devCfg = _devCfg;

            _btnSendStart.Enabled = false;
            _btnSendCancel.Enabled = true;
            BeginPauseable(_btnSendPause);
            _btnCopyManifest.Enabled = false;
            _lastPublishedManifestJson = null;
            _barSend.Value = 0;
            _txtSendLog.Text = "";

            AppendSendLog(string.Format("开始直传：{0}（{1}）→ {2} [{3}]",
                Path.GetFileName(src), FormatUtil.FormatBytes(new FileInfo(src).Length), targetName, CloudDeviceInboxEngine.GetChannelDisplayName(ch)));

            ThreadPool.QueueUserWorkItem(_ =>
            {
                string stageDir = Path.Combine(Path.GetTempPath(), "ctb_send_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                bool usedStage = false;
                try
                {
                    long fileSize = new FileInfo(src).Length;
                    long smallNoSplitBytes = (long)Math.Max(1, devCfg.SmallFileNoSplitMb) * 1024L * 1024L;
                    bool singleMode = (modeIdx == 0 && fileSize <= smallNoSplitBytes);

                    TransferManifestDto mf;
                    if (singleMode)
                    {
                        AppendSendLog(string.Format("第 1/3 步：文件 ≤ {0} MB，原文件直接直传（不切片、免本地复制），正在计算 SHA-256...", devCfg.SmallFileNoSplitMb));
                        mf = ChunkStreamEngine.BuildSingleFileManifest(src, ct, (d, tot, msg) =>
                        {
                            SafeUi(() =>
                            {
                                _barSend.Value = tot > 0 ? (int)Math.Min(20, d * 20 / tot) : 20;
                                _lblSendStatus.Text = msg;
                            });
                        });
                    }
                    else
                    {
                        usedStage = true;
                        bool useCount = (modeIdx == 0 || modeIdx == 1);
                        int partCount = modeIdx == 0 ? ComputeAutoPartCount(fileSize) : val;
                        long maxChunkBytes = (long)val * 1024L * 1024L;
                        AppendSendLog(modeIdx == 0
                            ? string.Format("第 1/3 步：大文件自动分包（共 {0} 份），正在零压缩切片并计算 SHA-256...", partCount)
                            : "第 1/3 步：正在零压缩流式切片并计算分卷 SHA-256...");
                        mf = ChunkStreamEngine.SplitFile(src, stageDir, useCount, partCount, maxChunkBytes, mergeTail, ct, (d, tot, msg) =>
                        {
                            SafeUi(() =>
                            {
                                _barSend.Value = tot > 0 ? (int)Math.Min(25, d * 25 / tot) : 25;
                                _lblSendStatus.Text = msg;
                            });
                        });
                    }

                    mf.Channel = ch;
                    mf.ChunkMode = singleMode ? "single" : (modeIdx == 2 ? "size" : "count");
                    mf.SenderDeviceId = devCfg.DeviceId;
                    mf.SenderDeviceName = devCfg.DeviceName;
                    mf.TargetDeviceId = targetId;
                    mf.TargetDeviceName = targetName;

                    int maxUploadWorkers = (singleMode || ch == "onedrive_local" || mf.Chunks.Count <= 1)
                        ? 1
                        : Math.Min(3, mf.Chunks.Count);

                    AppendSendLog(singleMode
                        ? string.Format("第 2/3 步：正在直传原文件至 {0}...", CloudDeviceInboxEngine.GetChannelDisplayName(ch))
                        : string.Format("第 2/3 步：开始 {0} 线程并发上传共 {1} 个分卷至 {2}...", maxUploadWorkers, mf.Chunks.Count, CloudDeviceInboxEngine.GetChannelDisplayName(ch)));

                    long totalBytes = Math.Max(1, mf.TotalBytes);
                    long[] partSent = new long[mf.Chunks.Count];
                    int completedParts = 0;
                    int nextIdx = -1;
                    Exception workerErr = null;
                    object folderLock = new object();
                    var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var swUp = Stopwatch.StartNew();

                    var workers = new Thread[maxUploadWorkers];
                    for (int w = 0; w < maxUploadWorkers; w++)
                    {
                        workers[w] = new Thread(() =>
                        {
                            try
                            {
                                while (true)
                                {
                                    linkedCts.Token.ThrowIfCancellationRequested();
                                    int idx = Interlocked.Increment(ref nextIdx);
                                    if (idx >= mf.Chunks.Count) break;

                                    var c = mf.Chunks[idx];
                                    string lp = singleMode ? src : Path.Combine(stageDir, c.PartName);
                                    string url, fid, s3k, folderId;

                                    CloudChunkTransferEngine.UploadPartStreamingEx(ch, appCfg, hubCfg, devCfg, lp, mf.TransferId, days, linkedCts.Token, (sent, ptot) =>
                                    {
                                        Interlocked.Exchange(ref partSent[idx], Math.Min(sent, c.Size));
                                        long overall = 0;
                                        for (int k = 0; k < partSent.Length; k++) overall += Interlocked.Read(ref partSent[k]);
                                        int pct = 25 + (int)Math.Min(68, overall * 68 / totalBytes);
                                        double secs = Math.Max(0.2, swUp.Elapsed.TotalSeconds);
                                        string spd = FormatUtil.FormatBytes((long)(overall / secs)) + "/s";
                                        int doneCnt = Thread.VolatileRead(ref completedParts);
                                        SafeUi(() =>
                                        {
                                            _barSend.Value = pct;
                                            _lblSendStatus.Text = singleMode
                                                ? string.Format("正在直传：{0} ({1}/{2} · {3})", c.PartName, FormatUtil.FormatBytes(overall), FormatUtil.FormatBytes(totalBytes), spd)
                                                : string.Format("并发上传中（已完成 {0}/{1} 卷 · {2}/{3} · {4}）", doneCnt, mf.Chunks.Count, FormatUtil.FormatBytes(overall), FormatUtil.FormatBytes(totalBytes), spd);
                                        });
                                    }, _pauseGate, out url, out fid, out s3k, out folderId);

                                    Interlocked.Exchange(ref partSent[idx], c.Size);
                                    c.DownloadUrl = url;
                                    c.FileId = fid;
                                    c.S3Key = s3k;
                                    if (!string.IsNullOrEmpty(folderId))
                                    {
                                        lock (folderLock) { if (string.IsNullOrEmpty(mf.CloudFolderId)) mf.CloudFolderId = folderId; }
                                    }
                                    int doneNow = Interlocked.Increment(ref completedParts);
                                    AppendSendLog(singleMode
                                        ? string.Format("  ✔ 原文件已上传完毕（{0}）", FormatUtil.FormatBytes(c.Size))
                                        : string.Format("  ✔ 分卷 {0}/{1} 已上传（{2}，总进度 {3}/{4}）", idx + 1, mf.Chunks.Count, FormatUtil.FormatBytes(c.Size), doneNow, mf.Chunks.Count));
                                }
                            }
                            catch (Exception ex)
                            {
                                if (Interlocked.CompareExchange(ref workerErr, ex, null) == null)
                                {
                                    try { linkedCts.Cancel(); } catch { }
                                }
                            }
                        }) { IsBackground = true };
                        workers[w].Start();
                    }

                    for (int w = 0; w < maxUploadWorkers; w++) workers[w].Join();
                    linkedCts.Dispose();
                    ct.ThrowIfCancellationRequested();
                    if (workerErr != null) throw workerErr;

                    AppendSendLog("第 3/3 步：正在发布云端收件箱清单（通知对端设备自动拉取）...");
                    SafeUi(() => { _barSend.Value = 95; _lblSendStatus.Text = "正在发布云端收件箱清单..."; });
                    CloudDeviceInboxEngine.PublishManifest(ch, appCfg, hubCfg, devCfg, mf);
                    try { CloudDeviceInboxEngine.HeartbeatDevice(ch, appCfg, hubCfg, devCfg); } catch { }

                    string mfJson = ChunkStreamEngine.SerializeManifest(mf);
                    if (usedStage) { try { Directory.Delete(stageDir, true); } catch { } }

                    AppendSendLog("🎉 发送完成！对端工具箱（" + targetName + "）将在约 15 秒内自动静默下载并合并到收件箱，无需任何人工操作！");

                    SafeUi(() =>
                    {
                        _btnSendStart.Enabled = true;
                        _btnSendCancel.Enabled = false;
                        EndPauseable(_btnSendPause);
                        _barSend.Value = 100;
                        _lastPublishedManifestJson = mfJson;
                        _btnCopyManifest.Enabled = true;
                        _lblSendStatus.Text = "✔ 已发送到云端收件箱！对端登录同账号后会自动静默接收并合并。";
                        ModernDialog.Show(this, "发送成功",
                            string.Format("✔ 「{0}」已发送到 {1} 云端收件箱！\n\n目标设备：{2}\n对端后台守护进程会自动静默多线程下载、校验 SHA-256 并合并落盘，无需粘贴任何链接或 JSON。",
                                mf.FileName, CloudDeviceInboxEngine.GetChannelDisplayName(ch), targetName),
                            ModernDialogType.Success);
                    });
                }
                catch (OperationCanceledException)
                {
                    try { Directory.Delete(stageDir, true); } catch { }
                    AppendSendLog("⏹ 已中止发送。");
                    SafeUi(() =>
                    {
                        _btnSendStart.Enabled = true;
                        _btnSendCancel.Enabled = false;
                        EndPauseable(_btnSendPause);
                        _lblSendStatus.Text = "⏹ 已中止发送。";
                    });
                }
                catch (Exception ex)
                {
                    try { Directory.Delete(stageDir, true); } catch { }
                    if (ct.IsCancellationRequested)
                    {
                        AppendSendLog("⏹ 已中止发送。");
                        SafeUi(() =>
                        {
                            _btnSendStart.Enabled = true;
                            _btnSendCancel.Enabled = false;
                            EndPauseable(_btnSendPause);
                            _lblSendStatus.Text = "⏹ 已中止发送。";
                        });
                        return;
                    }
                    AppendSendLog("❌ 发送失败：" + ex.Message);
                    SafeUi(() =>
                    {
                        _btnSendStart.Enabled = true;
                        _btnSendCancel.Enabled = false;
                        EndPauseable(_btnSendPause);
                        _lblSendStatus.Text = "❌ 发送失败：" + ex.Message;
                        ModernDialog.Show(this, "设备直传失败", ex.Message, ModernDialogType.Error);
                    });
                }
            });
        }

        // =====================================================================
        // Tab 1: 📥 云端收件箱（自动静默接收 & 手动管理）
        // =====================================================================
        void BuildInboxTab(TabPage page)
        {
            var card = new Panel { Size = new Size(752, 556), Dock = DockStyle.Fill, BackColor = UiTheme.CardBg, Padding = new Padding(14) };
            page.Controls.Add(card);
            card.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card.ClientRectangle, UiTheme.CardBorder, 6);

            var lblH = new Label
            {
                Location = new Point(16, 12), Size = new Size(720, 24),
                Font = UiTheme.FontBold(10.4F), ForeColor = UiTheme.Primary,
                Text = "📥 云端设备收件箱（后台守护每 15 秒自动静默巡检 Google Drive / OneDrive / WebDAV / S3）"
            };

            // 自动接收配置卡
            var optBox = new Panel { Location = new Point(16, 42), Size = new Size(720, 96), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, BackColor = Color.FromArgb(248, 250, 252) };
            optBox.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, optBox.ClientRectangle, UiTheme.CardBorder, 5);

            _chkAutoReceive = new CheckBox
            {
                Location = new Point(12, 10), Size = new Size(312, 22), Checked = _devCfg.IsAutoReceiveEnabled,
                Font = UiTheme.FontBold(8.6F), ForeColor = UiTheme.Primary,
                Text = "后台静默自动下载并合并到收件箱（推荐）"
            };
            _chkDelCloudAfter = new CheckBox
            {
                Location = new Point(328, 10), Size = new Size(242, 22), Checked = _devCfg.IsDeleteCloudAfterReceive,
                Text = "收完自动清理云端副本（省空间）"
            };
            _chkDelPartsAfter = new CheckBox
            {
                Location = new Point(574, 10), Size = new Size(138, 22), Checked = _devCfg.DeletePartsAfterMerge,
                Text = "删本地临时分卷"
            };

            _chkPreferIdm = new CheckBox
            {
                Location = new Point(12, 38), Size = new Size(260, 22), Checked = _devCfg.IsPreferIdmAutoReceive,
                Text = "OneDrive / S3 优先静默推入 IDM 队列"
            };
            var lTh = new Label { Location = new Point(282, 40), Size = new Size(96, 20), Text = "内置下载线程:", ForeColor = UiTheme.TextSub };
            _cboRecvThreads = new ComboBox { Location = new Point(380, 37), Size = new Size(78, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboRecvThreads.Items.AddRange(new object[] { "4 线程", "8 线程", "12 线程", "16 线程" });
            _cboRecvThreads.SelectedIndex = _devCfg.RangeThreads >= 16 ? 3 : (_devCfg.RangeThreads >= 12 ? 2 : (_devCfg.RangeThreads >= 8 ? 1 : 0));

            var lDir = new Label { Location = new Point(12, 68), Size = new Size(88, 20), Text = "收件箱目录:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtRecvDir = new TextBox { Location = new Point(102, 65), Size = new Size(450, 24), Text = _devCfg.InboxDir, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            var bPickDir = UiTheme.CreateButton("浏览...", 560, 64, 68, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            bPickDir.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            bPickDir.Click += (s, e) => { string d = FolderPicker.PickFolder("选择收件箱目录"); if (!string.IsNullOrEmpty(d)) { _txtRecvDir.Text = d; SaveInboxPrefs(); } };
            var bOpenDir = UiTheme.CreateButton("📂 打开", 634, 64, 74, 26, UiTheme.SuccessSoft, UiTheme.Success, true);
            bOpenDir.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            bOpenDir.Click += (s, e) => OpenInboxFolder();

            _chkAutoReceive.CheckedChanged += (s, e) => SaveInboxPrefs();
            _chkDelCloudAfter.CheckedChanged += (s, e) => SaveInboxPrefs();
            _chkDelPartsAfter.CheckedChanged += (s, e) => SaveInboxPrefs();
            _chkPreferIdm.CheckedChanged += (s, e) => SaveInboxPrefs();
            _cboRecvThreads.SelectedIndexChanged += (s, e) => SaveInboxPrefs();

            optBox.Controls.AddRange(new Control[]
            {
                _chkAutoReceive, _chkDelCloudAfter, _chkDelPartsAfter,
                _chkPreferIdm, lTh, _cboRecvThreads,
                lDir, _txtRecvDir, bPickDir, bOpenDir
            });

            // 状态栏 + 立即刷新 + 外部清单导入
            _lblInboxPollState = new Label
            {
                Location = new Point(16, 146), Size = new Size(444, 26), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.5F), ForeColor = UiTheme.Teal, TextAlign = ContentAlignment.MiddleLeft,
                Text = "正在读取云端收件箱..."
            };
            _btnRefreshInbox = UiTheme.CreateButton("🔄 立即巡检云端", 468, 144, 130, 28, UiTheme.PrimarySoft, UiTheme.Primary, true);
            _btnRefreshInbox.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnRefreshInbox.Click += (s, e) => RefreshCloudInboxAsync();

            _btnImportExternal = UiTheme.CreateButton("📋 导入外部清单...", 604, 144, 132, 28, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnImportExternal.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnImportExternal.Click += OnImportExternalManifestClick;

            _lvInbox = new DoubleBufferedListView
            {
                Location = new Point(16, 180), Size = new Size(720, 240),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                View = View.Details, FullRowSelect = true, GridLines = true, BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle
            };
            _lvInbox.Columns.Add("状态", 118, HorizontalAlignment.Center);
            _lvInbox.Columns.Add("文件名", 232, HorizontalAlignment.Left);
            _lvInbox.Columns.Add("大小", 84, HorizontalAlignment.Right);
            _lvInbox.Columns.Add("来源 / 通道", 148, HorizontalAlignment.Left);
            _lvInbox.Columns.Add("说明 / 时间", 128, HorizontalAlignment.Left);
            _lvInbox.DoubleClick += (s, e) =>
            {
                if (_lvInbox.SelectedItems.Count == 0) return;
                var rec = _lvInbox.SelectedItems[0].Tag as DeviceInboxLiveRecord;
                if (rec != null && !string.IsNullOrEmpty(rec.OutputPath) && File.Exists(rec.OutputPath))
                {
                    try { Process.Start("explorer.exe", "/select,\"" + rec.OutputPath + "\""); } catch { }
                    return;
                }
                OnDownloadSelectedClick(s, e);
            };

            _barRecv = new SmoothProgressBar { Location = new Point(16, 432), Size = new Size(720, 16), Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
            _lblRecvStatus = new Label
            {
                Location = new Point(16, 454), Size = new Size(720, 22), Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                ForeColor = UiTheme.TextSub, AutoEllipsis = true,
                Text = string.Format("默认收件箱：{0} ｜ 开启后台静默自动下载后，托盘守护每 15 秒自动巡检全部已配置通道并合并落盘。", _devCfg.InboxDir)
            };

            _btnDownloadSelected = UiTheme.CreateButton("⬇ 下载并合并选中项", 16, 488, 180, 38, UiTheme.Success, Color.White, true);
            _btnDownloadSelected.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnDownloadSelected.Click += OnDownloadSelectedClick;

            _btnDeleteCloudSelected = UiTheme.CreateButton("🗑 删除云端副本", 204, 488, 126, 38, UiTheme.DangerSoft, UiTheme.Danger, false);
            _btnDeleteCloudSelected.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnDeleteCloudSelected.Click += OnDeleteCloudSelectedClick;

            _btnRecvCancel = UiTheme.CreateButton("停止", 338, 488, 68, 38, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnRecvCancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnRecvCancel.Enabled = false;
            _btnRecvCancel.Click += (s, e) => CancelRunning();

            _btnRecvPause = UiTheme.CreateButton("⏸ 暂停", 414, 488, 72, 38, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnRecvPause.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnRecvPause.Enabled = false;
            _btnRecvPause.Click += (s, e) => TogglePause(_btnRecvPause, _lblRecvStatus);

            var btnOpenInboxBottom = UiTheme.CreateButton("📂 打开收件箱文件夹", 568, 488, 168, 38, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnOpenInboxBottom.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            btnOpenInboxBottom.Click += (s, e) => OpenInboxFolder();

            card.Controls.AddRange(new Control[]
            {
                lblH, optBox, _lblInboxPollState, _btnRefreshInbox, _btnImportExternal,
                _lvInbox, _barRecv, _lblRecvStatus,
                _btnDownloadSelected, _btnDeleteCloudSelected, _btnRecvCancel, _btnRecvPause, btnOpenInboxBottom
            });
        }

        void OpenInboxFolder()
        {
            string d = (_txtRecvDir.Text ?? "").Trim();
            if (string.IsNullOrEmpty(d)) d = _devCfg.InboxDir;
            try
            {
                Directory.CreateDirectory(d);
                Process.Start("explorer.exe", "\"" + d + "\"");
            }
            catch { }
        }

        void SaveInboxPrefs()
        {
            int[] thMap = { 4, 8, 12, 16 };
            _devCfg.AutoReceiveCloud = _chkAutoReceive.Checked;
            _devCfg.DeleteCloudAfterReceive = _chkDelCloudAfter.Checked;
            _devCfg.DeletePartsAfterMerge = _chkDelPartsAfter.Checked;
            _devCfg.PreferIdmAutoReceive = _chkPreferIdm.Checked;
            _devCfg.RangeThreads = thMap[Math.Max(0, Math.Min(3, _cboRecvThreads.SelectedIndex))];
            string d = (_txtRecvDir.Text ?? "").Trim();
            if (!string.IsNullOrEmpty(d)) _devCfg.InboxDir = d;
            _devCfg.Save();
        }

        void RefreshCloudInboxAsync()
        {
            _btnRefreshInbox.Enabled = false;
            _lblInboxPollState.Text = "正在巡检所有已登录云端收件箱...";
            var appCfg = AppConfig.LoadUnified();
            var hubCfg = ProxyHubConfig.Load();
            var devCfg = DeviceTransferConfig.Load();
            _devCfg = devCfg;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                var all = new List<CloudInboxItem>();
                var ready = CloudDeviceInboxEngine.ListReadyCloudChannels(appCfg);
                var errs = new List<string>();
                foreach (string ch in ready)
                {
                    try
                    {
                        all.AddRange(CloudDeviceInboxEngine.ListPendingManifests(ch, appCfg, hubCfg, devCfg));
                    }
                    catch (Exception ex) { errs.Add(CloudDeviceInboxEngine.GetChannelDisplayName(ch) + ": " + ex.Message); }
                }

                SafeUi(() =>
                {
                    _btnRefreshInbox.Enabled = true;
                    _cloudItems = all;
                    if (ready.Count == 0)
                        _lblInboxPollState.Text = "⚠ 尚未配置 Google Drive / OneDrive / WebDAV / S3，请先到「🔑 账号与同步」配置。";
                    else if (errs.Count > 0)
                        _lblInboxPollState.Text = "⚠ 部分通道巡检异常：" + string.Join("；", errs.ToArray());
                    else
                        _lblInboxPollState.Text = string.Format("✔ 已巡检 {0}（云端共 {1} 条任务）",
                            string.Join(" / ", ready.ConvertAll(CloudDeviceInboxEngine.GetChannelDisplayName).ToArray()), all.Count);
                    RenderInboxList();
                });
            });
        }

        void RefreshLocalLiveStatusView()
        {
            var st = DeviceInboxStatusFile.Load();
            if (!string.IsNullOrEmpty(st.LastPollNote) && _btnRefreshInbox.Enabled)
            {
                string ts = FormatFriendlySeen(st.LastPollUtc);
                _lblInboxPollState.Text = string.Format("● 守护运行中 · {0}（{1}）", st.LastPollNote, ts);
            }
            RenderInboxList();
        }

        static string GetInboxTagTransferId(object tag)
        {
            var ci = tag as CloudInboxItem;
            if (ci != null && ci.Manifest != null) return ci.Manifest.TransferId ?? "";
            var lr = tag as DeviceInboxLiveRecord;
            if (lr != null) return lr.TransferId ?? "";
            return "";
        }

        void RenderInboxList(bool forceRebuild = false)
        {
            var live = DeviceInboxStatusFile.Load();
            var liveMap = new Dictionary<string, DeviceInboxLiveRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in live.Records)
                if (r != null && !string.IsNullOrEmpty(r.TransferId)) liveMap[r.TransferId] = r;

            var rows = new List<Tuple<string, string, string, string, string, object>>();
            var shownIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sigSb = new System.Text.StringBuilder();

            foreach (var item in _cloudItems)
            {
                if (item == null || item.Manifest == null) continue;
                var mf = item.Manifest;
                string tid = mf.TransferId ?? "";
                shownIds.Add(tid);

                DeviceInboxLiveRecord lr;
                liveMap.TryGetValue(tid, out lr);

                string stText;
                if (item.IsMine) stText = "📤 本机发出";
                else if (lr != null && lr.Status == "downloading") stText = "⬇ 下载中 " + lr.Percent + "%";
                else if (lr != null && lr.Status == "merging") stText = "🔀 校验合并中";
                else if (lr != null && lr.Status == "done") stText = "✔ 已落盘";
                else if (item.AlreadyReceived) stText = "✔ 已接收";
                else if (!item.IsForMe) stText = "⏭ 发给其他机";
                else stText = "⏳ 待自动接收";

                string fromStr = (mf.SenderDeviceName ?? "远端") + " · " + CloudDeviceInboxEngine.GetChannelDisplayName(item.Channel);
                string note = lr != null && !string.IsNullOrEmpty(lr.Message) ? lr.Message : FormatFriendlySeen(mf.CreatedUtc);
                rows.Add(Tuple.Create(stText, mf.FileName ?? "", FormatUtil.FormatBytes(mf.TotalBytes), fromStr, note, (object)item));
                sigSb.Append("C|").Append(tid).Append('|').Append(stText).Append('|').Append(note).Append('\n');
            }

            foreach (var r in live.Records)
            {
                if (r == null || string.IsNullOrEmpty(r.TransferId) || shownIds.Contains(r.TransferId)) continue;
                string stText = r.Status == "done" ? "✅ 已接收落盘"
                    : (r.Status == "downloading" ? ("⬇ 下载中 " + r.Percent + "%")
                    : (r.Status == "merging" ? "🔀 合并校验中"
                    : (r.Status == "idm_queued" ? "🚀 IDM队列中" : "❌ 失败")));

                string fromStr = (r.SenderName ?? "远端") + " · " + CloudDeviceInboxEngine.GetChannelDisplayName(r.Channel);
                string note = !string.IsNullOrEmpty(r.Message) ? r.Message : FormatFriendlySeen(r.UpdatedUtc);
                rows.Add(Tuple.Create(stText, r.FileName ?? "", FormatUtil.FormatBytes(r.TotalBytes), fromStr, note, (object)r));
                sigSb.Append("L|").Append(r.TransferId).Append('|').Append(stText).Append('|').Append(note).Append('\n');
            }

            string newSig = sigSb.ToString();
            if (!forceRebuild && string.Equals(newSig, _lastInboxRenderSig, StringComparison.Ordinal))
                return;
            _lastInboxRenderSig = newSig;

            string selTid = _lvInbox.SelectedItems.Count > 0 ? GetInboxTagTransferId(_lvInbox.SelectedItems[0].Tag) : "";
            int topIdx = _lvInbox.TopItem != null ? _lvInbox.TopItem.Index : -1;

            _lvInbox.BeginUpdate();
            _lvInbox.Items.Clear();
            foreach (var row in rows)
            {
                var li = new ListViewItem(row.Item1) { Tag = row.Item6 };
                li.SubItems.Add(row.Item2);
                li.SubItems.Add(row.Item3);
                li.SubItems.Add(row.Item4);
                li.SubItems.Add(row.Item5);
                if (!string.IsNullOrEmpty(selTid) && string.Equals(GetInboxTagTransferId(row.Item6), selTid, StringComparison.OrdinalIgnoreCase))
                    li.Selected = true;
                _lvInbox.Items.Add(li);
            }
            if (topIdx >= 0 && topIdx < _lvInbox.Items.Count)
            {
                try { _lvInbox.TopItem = _lvInbox.Items[topIdx]; } catch { }
            }
            _lvInbox.EndUpdate();
        }

        void OnDownloadSelectedClick(object sender, EventArgs e)
        {
            if (_lvInbox.SelectedItems.Count == 0)
            {
                ModernDialog.Show(this, "提示", "请先在列表中选中一条云端任务。", ModernDialogType.Warning);
                return;
            }
            var item = _lvInbox.SelectedItems[0].Tag as CloudInboxItem;
            if (item == null)
            {
                var rec = _lvInbox.SelectedItems[0].Tag as DeviceInboxLiveRecord;
                if (rec != null && !string.IsNullOrEmpty(rec.OutputPath) && File.Exists(rec.OutputPath))
                {
                    try { Process.Start("explorer.exe", "/select,\"" + rec.OutputPath + "\""); } catch { }
                    return;
                }
                ModernDialog.Show(this, "提示", "该条目是已清理云端副本的历史记录，无法重复下载。", ModernDialogType.Info);
                return;
            }

            StartManualReceiveItem(item);
        }

        void StartManualReceiveItem(CloudInboxItem item)
        {
            SaveInboxPrefs();
            CancelRunning();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            var appCfg = AppConfig.LoadUnified();
            var hubCfg = ProxyHubConfig.Load();
            var devCfg = DeviceTransferConfig.Load();

            _btnDownloadSelected.Enabled = false;
            _btnRecvCancel.Enabled = true;
            BeginPauseable(_btnRecvPause);
            _barRecv.Value = 0;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string outFile = CloudDeviceInboxEngine.DownloadAndMergeItem(item, appCfg, hubCfg, devCfg, ct, (pct, msg) =>
                    {
                        SafeUi(() => { _barRecv.Value = pct; _lblRecvStatus.Text = msg; });
                    }, _pauseGate);
                    SafeUi(() =>
                    {
                        _btnDownloadSelected.Enabled = true;
                        _btnRecvCancel.Enabled = false;
                        EndPauseable(_btnRecvPause);
                        _barRecv.Value = 100;
                        RefreshCloudInboxAsync();
                        if (!string.IsNullOrEmpty(outFile))
                            ModernDialog.Show(this, "接收并合并成功", "✔ 文件已校验 SHA-256 并安全落盘：\n" + outFile, ModernDialogType.Success);
                        else
                            ModernDialog.Show(this, "已推入 IDM 队列", "已将分卷推送至 IDM 多线程队列，下载完毕后守护会自动合并。", ModernDialogType.Success);
                    });
                }
                catch (OperationCanceledException)
                {
                    SafeUi(() =>
                    {
                        _btnDownloadSelected.Enabled = true;
                        _btnRecvCancel.Enabled = false;
                        EndPauseable(_btnRecvPause);
                        _lblRecvStatus.Text = "⏹ 已中止接收（已下载的分卷已保留，可稍后继续接收）。";
                    });
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested)
                    {
                        SafeUi(() =>
                        {
                            _btnDownloadSelected.Enabled = true;
                            _btnRecvCancel.Enabled = false;
                            EndPauseable(_btnRecvPause);
                            _lblRecvStatus.Text = "⏹ 已中止接收（已下载的分卷已保留，可稍后继续接收）。";
                        });
                        return;
                    }
                    SafeUi(() =>
                    {
                        _btnDownloadSelected.Enabled = true;
                        _btnRecvCancel.Enabled = false;
                        EndPauseable(_btnRecvPause);
                        _lblRecvStatus.Text = "❌ 接收失败：" + ex.Message;
                        ModernDialog.Show(this, "接收下载失败", ex.Message, ModernDialogType.Error);
                    });
                }
            });
        }

        void OnDeleteCloudSelectedClick(object sender, EventArgs e)
        {
            if (_lvInbox.SelectedItems.Count == 0)
            {
                ModernDialog.Show(this, "提示", "请先在列表中选中一条要删除的记录。", ModernDialogType.Info);
                return;
            }
            var item = _lvInbox.SelectedItems[0].Tag as CloudInboxItem;
            if (item == null || item.Manifest == null)
            {
                var rec = _lvInbox.SelectedItems[0].Tag as DeviceInboxLiveRecord;
                if (rec == null) return;
                if (MessageBox.Show(
                    "「" + rec.FileName + "」当前仅剩本地收件箱记录（云端副本已被自动清理或已不存在）。\n\n是否从本地收件箱列表中移除此记录？（不会删除已落盘到桌面的文件）",
                    "移除本地记录", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                DeviceInboxStatusFile.RemoveRecord(rec.TransferId);
                _lblRecvStatus.Text = "✔ 已从本地收件箱列表移除记录：" + rec.FileName;
                RenderInboxList(true);
                return;
            }
            if (MessageBox.Show("确定删除云端任务「" + item.Manifest.FileName + "」及其所有云端分卷吗？", "删除云端副本",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            var appCfg = AppConfig.LoadUnified();
            var hubCfg = ProxyHubConfig.Load();
            var devCfg = _devCfg;
            _lblRecvStatus.Text = "正在清理云端副本...";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    CloudDeviceInboxEngine.DeleteCloudTransfer(item.Channel, appCfg, hubCfg, devCfg, item);
                    DeviceInboxStatusFile.RemoveRecord(item.Manifest.TransferId);
                    SafeUi(() => { _lblRecvStatus.Text = "✔ 已清理云端副本。"; RefreshCloudInboxAsync(); });
                }
                catch (Exception ex)
                {
                    SafeUi(() => ModernDialog.Show(this, "删除失败", ex.Message, ModernDialogType.Error));
                }
            });
        }

        void OnImportExternalManifestClick(object sender, EventArgs e)
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("📂 从本地 .tbmanifest.json 文件导入...", null, (s2, e2) =>
            {
                using (var ofd = new OpenFileDialog { Title = "选择外部 .tbmanifest.json 清单", Filter = "传输清单 (*.tbmanifest.json)|*.tbmanifest.json|JSON (*.json)|*.json" })
                    if (ofd.ShowDialog(this) == DialogResult.OK) ImportAndReceiveExternalManifestFile(ofd.FileName);
            });
            menu.Items.Add("📋 从剪贴板导入分享文本 (CTB-SHARE1) / 清单 JSON", null, (s2, e2) =>
            {
                try
                {
                    string clip = Clipboard.GetText();
                    var mf = TransferShareText.Decode(clip);
                    ConfirmAndReceiveExternalManifest(mf);
                }
                catch (Exception ex) { ModernDialog.Show(this, "清单解析失败", ex.Message, ModernDialogType.Warning); }
            });
            menu.Show(_btnImportExternal, new Point(0, _btnImportExternal.Height));
        }

        void ImportAndReceiveExternalManifestFile(string path)
        {
            try { ConfirmAndReceiveExternalManifest(ChunkStreamEngine.LoadManifest(path)); }
            catch (Exception ex) { ModernDialog.Show(this, "读取清单失败", ex.Message, ModernDialogType.Error); }
        }

        void ConfirmAndReceiveExternalManifest(TransferManifestDto mf)
        {
            string chName = CloudDeviceInboxEngine.GetChannelDisplayName(mf.Channel);
            string shareHint = string.Equals(mf.Channel, "s3", StringComparison.OrdinalIgnoreCase)
                ? "\n\n（S3 预签名直链免登录，非同账号亦可直接下载）"
                : "\n\n（非同账号提示：该通道直链可能需要发送方账号授权；若下载 401/403，请登录发送方同渠道账号后重试，或请对方改用 S3 分享。）";
            if (MessageBox.Show(string.Format("检测到外部分享清单：\n\n文件：{0}\n大小：{1}（共 {2} 卷）\n通道：{3}{4}\n\n是否立即下载并校验合并到收件箱？",
                mf.FileName, FormatUtil.FormatBytes(mf.TotalBytes), mf.Chunks.Count, chName, shareHint),
                "接收外部分享清单", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            var item = new CloudInboxItem
            {
                Channel = mf.Channel ?? "s3",
                RemoteManifestId = null, // 外部分享导入不删除发送方云端副本
                RemoteFolderId = null,
                Manifest = mf,
                IsMine = false,
                IsForMe = true,
                AlreadyReceived = false
            };
            StartManualReceiveItem(item);
        }

        // =====================================================================
        // Tab 2: 🔪 独立本地零压缩极速切片 / 合并（Telegram 大包专用）
        // =====================================================================
        void BuildSplitTab(TabPage page)
        {
            var card = new Panel { Size = new Size(752, 556), Dock = DockStyle.Fill, BackColor = UiTheme.CardBg, Padding = new Padding(14) };
            page.Controls.Add(card);
            card.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card.ClientRectangle, UiTheme.CardBorder, 6);

            var lblH = new Label
            {
                Location = new Point(16, 14), Size = new Size(720, 24),
                Font = UiTheme.FontBold(10.2F), ForeColor = UiTheme.Primary,
                Text = "🔪 本地离线极速切片 / 合并（纯本地不自动上传 · 6GB 秒级切 10 份 · 兼作 Telegram 2GB/600MB 分包工具）"
            };

            var l1 = new Label { Location = new Point(16, 52), Size = new Size(88, 22), Text = "源文件:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtSplitSrc = new TextBox { Location = new Point(108, 50), Size = new Size(538, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            _txtSplitSrc.TextChanged += (s, e) => UpdateSplitPreview();
            var bPickSrc = UiTheme.CreateButton("选择文件...", 654, 49, 82, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            bPickSrc.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            bPickSrc.Click += (s, e) =>
            {
                using (var ofd = new OpenFileDialog { Title = "选择需要切片的大文件", Filter = "所有文件|*.*" })
                {
                    if (ofd.ShowDialog(this) == DialogResult.OK)
                    {
                        _txtSplitSrc.Text = ofd.FileName;
                        if (string.IsNullOrEmpty(_txtSplitOut.Text))
                            _txtSplitOut.Text = Path.GetDirectoryName(ofd.FileName) ?? "";
                    }
                }
            };

            var l2 = new Label { Location = new Point(16, 86), Size = new Size(88, 22), Text = "输出目录:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtSplitOut = new TextBox { Location = new Point(108, 84), Size = new Size(538, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            var bPickOut = UiTheme.CreateButton("浏览...", 654, 83, 82, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            bPickOut.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            bPickOut.Click += (s, e) => { string d = FolderPicker.PickFolder("选择分卷输出文件夹"); if (!string.IsNullOrEmpty(d)) _txtSplitOut.Text = d; };

            var modeBox = new Panel { Location = new Point(16, 122), Size = new Size(720, 114), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, BackColor = Color.FromArgb(248, 250, 252) };
            modeBox.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, modeBox.ClientRectangle, UiTheme.CardBorder, 5);

            _radByCount = new RadioButton { Location = new Point(14, 14), Size = new Size(190, 24), Checked = _devCfg.SplitMode != "size", Text = "模式 A · 严格均分总份数：" };
            _numParts = new NumericUpDown { Location = new Point(210, 14), Size = new Size(74, 24), Minimum = 2, Maximum = 200, Value = _devCfg.SplitParts };
            var lblPartsU = new Label { Location = new Point(290, 16), Size = new Size(340, 22), Text = "份（例如 6GB ÷ 10 → 10 个约 615MB 分包）", ForeColor = UiTheme.TextSub };

            _radBySize = new RadioButton { Location = new Point(14, 48), Size = new Size(190, 24), Checked = _devCfg.SplitMode == "size", Text = "模式 B · 按单包上限大小：" };
            _numChunkMb = new NumericUpDown { Location = new Point(210, 48), Size = new Size(74, 24), Minimum = 1, Maximum = 4096, Value = _devCfg.MaxChunkMb };
            var lblMbU = new Label { Location = new Point(290, 50), Size = new Size(280, 22), Text = "MB / 包（适配 600MB / 1900MB 限制）", ForeColor = UiTheme.TextSub };

            _chkMergeTail = new CheckBox
            {
                Location = new Point(32, 80), Size = new Size(640, 24), Checked = _devCfg.MergeSmallTail,
                Text = "若最后一份余数不足单包 35%，自动并入前一包（防止 6GB 按 600MB 切出多余碎尾包）"
            };

            _radByCount.CheckedChanged += (s, e) => UpdateSplitPreview();
            _radBySize.CheckedChanged += (s, e) => UpdateSplitPreview();
            _numParts.ValueChanged += (s, e) => UpdateSplitPreview();
            _numChunkMb.ValueChanged += (s, e) => UpdateSplitPreview();
            _chkMergeTail.CheckedChanged += (s, e) => UpdateSplitPreview();

            modeBox.Controls.AddRange(new Control[] { _radByCount, _numParts, lblPartsU, _radBySize, _numChunkMb, lblMbU, _chkMergeTail });

            _lblSplitPreview = new Label
            {
                Location = new Point(16, 248), Size = new Size(720, 46), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.8F), ForeColor = UiTheme.Teal, BackColor = UiTheme.SuccessSoft,
                Padding = new Padding(10, 6, 10, 6), Text = "请选择或拖入任意大文件，实时预估分卷数量与每卷大小..."
            };

            _barSplit = new SmoothProgressBar { Location = new Point(16, 310), Size = new Size(720, 16), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            _lblSplitStatus = new Label { Location = new Point(16, 334), Size = new Size(720, 22), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, ForeColor = UiTheme.TextSub, Text = "就绪 — 纯本地离线切片（不走网络上传）；如需自动传到另一台电脑，请切换第 1 页「📤 发送到我的设备」。" };

            _btnStartSplit = UiTheme.CreateButton("🔪 开始极速切片", 16, 374, 164, 36, UiTheme.Primary, Color.White, true);
            _btnStartSplit.Click += OnStartLocalSplitClick;

            _btnCancelSplit = UiTheme.CreateButton("停止", 190, 374, 76, 36, UiTheme.DangerSoft, UiTheme.Danger, false);
            _btnCancelSplit.Enabled = false;
            _btnCancelSplit.Click += (s, e) => CancelRunning();

            _btnLocalMerge = UiTheme.CreateButton("🔀 从本地 .tbmanifest.json 合并还原...", 468, 374, 268, 36, UiTheme.SuccessSoft, UiTheme.Success, true);
            _btnLocalMerge.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnLocalMerge.Click += OnManualMergeManifestClick;

            card.Controls.AddRange(new Control[] { lblH, l1, _txtSplitSrc, bPickSrc, l2, _txtSplitOut, bPickOut, modeBox, _lblSplitPreview, _barSplit, _lblSplitStatus, _btnStartSplit, _btnCancelSplit, _btnLocalMerge });
        }

        void UpdateSplitPreview()
        {
            string f = (_txtSplitSrc.Text ?? "").Trim().Trim('"');
            if (string.IsNullOrEmpty(f) || !File.Exists(f))
            {
                _lblSplitPreview.Text = "请选择或拖入任意大文件，实时预估分卷数量与每卷大小...";
                return;
            }
            long sz = new FileInfo(f).Length;
            var parts = ChunkStreamEngine.ComputeSplitSizes(sz, _radByCount.Checked, (int)_numParts.Value, (long)_numChunkMb.Value * 1024L * 1024L, _chkMergeTail.Checked);
            long minSz = long.MaxValue, maxSz = 0;
            foreach (long s in parts) { if (s < minSz) minSz = s; if (s > maxSz) maxSz = s; }
            _lblSplitPreview.Text = string.Format(
                "📄 文件：{0}（{1}）\r\n📦 预计切为 {2} 份（单卷约 {3} ~ {4}）+ 1 份 .tbmanifest.json 清单",
                Path.GetFileName(f), FormatUtil.FormatBytes(sz), parts.Count, FormatUtil.FormatBytes(minSz), FormatUtil.FormatBytes(maxSz));
        }

        void OnStartLocalSplitClick(object sender, EventArgs e)
        {
            string src = (_txtSplitSrc.Text ?? "").Trim().Trim('"');
            string outDir = (_txtSplitOut.Text ?? "").Trim().Trim('"');
            if (string.IsNullOrEmpty(src) || !File.Exists(src)) { ModernDialog.Show(this, "提示", "请先选择有效源文件。", ModernDialogType.Warning); return; }
            if (string.IsNullOrEmpty(outDir)) outDir = Path.GetDirectoryName(src);

            bool byCount = _radByCount.Checked;
            int cnt = (int)_numParts.Value;
            long maxBytes = (long)_numChunkMb.Value * 1024L * 1024L;
            bool mergeTail = _chkMergeTail.Checked;

            _devCfg.SplitMode = byCount ? "count" : "size";
            _devCfg.SplitParts = cnt;
            _devCfg.MaxChunkMb = (int)_numChunkMb.Value;
            _devCfg.MergeSmallTail = mergeTail;
            _devCfg.Save();

            CancelRunning();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _btnStartSplit.Enabled = false;
            _btnCancelSplit.Enabled = true;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var mf = ChunkStreamEngine.SplitFile(src, outDir, byCount, cnt, maxBytes, mergeTail, ct, (done, tot, msg) =>
                    {
                        SafeUi(() =>
                        {
                            _barSplit.Value = tot > 0 ? (int)Math.Min(100, done * 100 / tot) : 100;
                            _lblSplitStatus.Text = msg;
                        });
                    });
                    SafeUi(() =>
                    {
                        _btnStartSplit.Enabled = true;
                        _btnCancelSplit.Enabled = false;
                        _barSplit.Value = 100;
                        ModernDialog.Show(this, "切片完成", string.Format("✔ 已生成 {0} 个分卷及校验清单：\n{1}", mf.Chunks.Count, Path.Combine(outDir, mf.FileName + ".tbmanifest.json")), ModernDialogType.Success);
                    });
                }
                catch (Exception ex)
                {
                    SafeUi(() =>
                    {
                        _btnStartSplit.Enabled = true;
                        _btnCancelSplit.Enabled = false;
                        _lblSplitStatus.Text = "❌ 切片失败：" + ex.Message;
                        ModernDialog.Show(this, "切片失败", ex.Message, ModernDialogType.Error);
                    });
                }
            });
        }

        void OnManualMergeManifestClick(object sender, EventArgs e)
        {
            using (var ofd = new OpenFileDialog { Title = "选择 .tbmanifest.json 清单进行本地合并", Filter = "传输清单 (*.tbmanifest.json)|*.tbmanifest.json|JSON (*.json)|*.json" })
            {
                if (ofd.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    var mf = ChunkStreamEngine.LoadManifest(ofd.FileName);
                    string partsDir = Path.GetDirectoryName(ofd.FileName);
                    string outDir = FolderPicker.PickFolder("选择合并还原文件的保存目录") ?? partsDir;
                    CancelRunning();
                    _cts = new CancellationTokenSource();
                    var ct = _cts.Token;
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            string outFile = ChunkStreamEngine.MergeAndVerify(mf, partsDir, outDir, false, ct, (d, tot, msg) =>
                            {
                                SafeUi(() => { _barSplit.Value = tot > 0 ? (int)Math.Min(100, d * 100 / tot) : 100; _lblSplitStatus.Text = msg; });
                            });
                            SafeUi(() => ModernDialog.Show(this, "合并完成", "✔ 已通过 SHA-256 校验并还原：\n" + outFile, ModernDialogType.Success));
                        }
                        catch (Exception ex)
                        {
                            SafeUi(() => ModernDialog.Show(this, "合并未就绪/失败", ex.Message, ModernDialogType.Warning));
                        }
                    });
                }
                catch (Exception ex) { ModernDialog.Show(this, "读取清单失败", ex.Message, ModernDialogType.Error); }
            }
        }

        void SafeUi(Action act)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { if (InvokeRequired) BeginInvoke(act); else act(); } catch { }
        }
    }
}
