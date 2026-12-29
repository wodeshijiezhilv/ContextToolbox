// CloudSyncControl.cs
// 右键菜单工具箱统一账号登录（OneDrive / Google Drive / 百度网盘 / Dropbox / WebDAV / S3）与加密云同步面板
// 以工具箱自身配置、多云商密钥、SQLite台账与外置菜单为主体，支持顺带同步 V2rayN / SubProbe
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace ContextToolbox
{
    internal class CloudSyncControl : UserControl
    {
        readonly Func<AppConfig> _getAppConfig;
        readonly Action _onAfterRestore;
        readonly bool _compactMode;

        ProxyHubConfig _hubCfg;
        readonly Dictionary<string, WebDavProfile> _wdDrafts = new Dictionary<string, WebDavProfile>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> _brokerDrafts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string _activeWdId = "jianguoyun";
        bool _suppressWdPresetEvent;
        bool _showBrokerPlain = false;

        CheckBox _chkScopeToolbox, _chkScopeAudit, _chkScopeV2rayN, _chkScopeSubProbe;
        Label _lblWdPresetRow, _lblV2DirRow;
        ComboBox _cboWdPreset;
        Button _btnInlineTest;
        Button _btnToggleBrokerVis;
        TableLayoutPanel _syncTbl;
        Panel _pnlV2DirRow;
        TextBox _txtV2Dir;
        ComboBox _cboSyncChannel;
        Label _lblTargetRow, _lblCredRow;
        TextBox _txtSyncTarget;
        TableLayoutPanel _wdSplit;
        Panel _oauthRow;
        Label _lblOAuthState;
        Button _btnOAuthDirect, _btnOAuthLogin, _btnOAuthUnbind;
        TextBox _txtWebDavUser, _txtWebDavPass, _txtSyncPwd;
        CheckBox _chkCloseV2OnRestore;
        Label _lblSyncStatus;
        Button _btnSyncPush, _btnBackupList, _btnSyncPull;
        CancellationTokenSource _oauthCts;

        internal ComboBox SyncChannelControl { get { return _cboSyncChannel; } }
        internal ComboBox WebDavPresetControl { get { return _cboWdPreset; } }
        internal TextBox SyncTargetControl { get { return _txtSyncTarget; } }
        internal TextBox WebDavUserControl { get { return _txtWebDavUser; } }
        internal TextBox WebDavPassControl { get { return _txtWebDavPass; } }
        internal TextBox SyncPassphraseControl { get { return _txtSyncPwd; } }
        internal TextBox V2rayNDirControl { get { return _txtV2Dir; } }
        internal Button OAuthDirectButton { get { return _btnOAuthDirect; } }
        internal Button SyncPushButton { get { return _btnSyncPush; } }

        public CloudSyncControl(Func<AppConfig> getAppConfig, Action onAfterRestore, bool compactMode)
        {
            _getAppConfig = getAppConfig;
            _onAfterRestore = onAfterRestore;
            _compactMode = compactMode;
            _hubCfg = ProxyHubConfig.Load();
            InitWebDavDrafts();

            DoubleBuffered = true;
            BackColor = UiTheme.CardBg;
            BuildUi();
        }

        void InitWebDavDrafts()
        {
            _wdDrafts.Clear();
            string activeId;
            var loaded = CloudAccountStore.LoadWebDavProfilesWithMigration(_hubCfg, out activeId);
            foreach (var p in loaded)
                if (p != null && !string.IsNullOrEmpty(p.Id)) _wdDrafts[p.Id] = p.Clone();

            foreach (var preset in WebDavPresets.All)
            {
                if (!_wdDrafts.ContainsKey(preset.Id))
                {
                    _wdDrafts[preset.Id] = new WebDavProfile
                    {
                        Id = preset.Id,
                        Name = preset.ShortName,
                        Url = preset.DefaultUrl,
                        User = "",
                        Password = ""
                    };
                }
            }
            _activeWdId = string.IsNullOrEmpty(activeId) ? "jianguoyun" : activeId.ToLowerInvariant();
            if (!_wdDrafts.ContainsKey(_activeWdId)) _activeWdId = "jianguoyun";
        }

        void BuildUi()
        {
            var syncTbl = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 3,
                RowCount = 11,
                BackColor = UiTheme.CardBg,
                Padding = _compactMode ? new Padding(0) : new Padding(4)
            };
            syncTbl.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 98F));
            syncTbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            syncTbl.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 66F));

            var lblTitle = new Label
            {
                Dock = DockStyle.Fill,
                Height = 26,
                Font = UiTheme.FontBold(_compactMode ? 9.4F : 9.8F),
                ForeColor = UiTheme.Primary,
                TextAlign = ContentAlignment.MiddleLeft,
                Text = "🔑 右键工具箱账号登录与配置加密云同步（支持顺带 V2rayN）"
            };
            syncTbl.Controls.Add(lblTitle, 0, 0);
            syncTbl.SetColumnSpan(lblTitle, 3);

            bool hasV2Dir = Directory.Exists(Path.Combine((_hubCfg.V2rayNDir ?? "").Trim(), "guiConfigs"));
            bool hasSpDir = Directory.Exists((_hubCfg.SubProbeDir ?? "").Trim())
                && (File.Exists(Path.Combine((_hubCfg.SubProbeDir ?? "").Trim(), "config.json"))
                    || File.Exists(Path.Combine((_hubCfg.SubProbeDir ?? "").Trim(), "data", "selected_nodes.json")));

            var scopeFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = true,
                MaximumSize = new Size(_compactMode ? 430 : 640, 0),
                Margin = new Padding(0, 0, 0, 4)
            };
            _chkScopeToolbox  = new CheckBox { AutoSize = true, Checked = true, Text = "工具箱设置+多云商+外置右键", Margin = new Padding(0, 2, 8, 2) };
            _chkScopeAudit    = new CheckBox { AutoSize = true, Checked = true, Text = "混淆密钥库&台账", Margin = new Padding(0, 2, 8, 2) };
            _chkScopeV2rayN   = new CheckBox { AutoSize = true, Checked = hasV2Dir, Text = "顺带 V2rayN", Margin = new Padding(0, 2, 8, 2), ForeColor = UiTheme.TextSub };
            _chkScopeSubProbe = new CheckBox { AutoSize = true, Checked = hasSpDir, Text = "顺带 SubProbe", Margin = new Padding(0, 2, 0, 2), ForeColor = UiTheme.TextSub };
            _chkScopeV2rayN.CheckedChanged += (s, e) => UpdateV2Visibility();
            scopeFlow.Controls.AddRange(new Control[] { _chkScopeToolbox, _chkScopeAudit, _chkScopeV2rayN, _chkScopeSubProbe });
            syncTbl.Controls.Add(scopeFlow, 0, 1);
            syncTbl.SetColumnSpan(scopeFlow, 3);

            syncTbl.Controls.Add(new Label { Dock = DockStyle.Fill, Text = "同步渠道:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft }, 0, 2);
            _cboSyncChannel = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(0, 3, 4, 3) };
            _cboSyncChannel.Items.AddRange(new object[]
            {
                "S3 对象存储（复用设置 / Altare / R2 / 甲骨文）",
                "WebDAV 多服务商（InfiniCLOUD / 坚果云 / Alist / NAS）",
                "OneDrive（账号登录 · 免翻墙推荐）",
                "Google Drive（账号登录 · 走代理）",
                "百度网盘（账号登录 · 国内直连）",
                "Dropbox（账号登录 · 走代理）",
                "本地 / 同步盘加密包 (.enc)"
            });
            SelectChannelInCombo((_hubCfg.SyncChannel ?? "s3").ToLowerInvariant());
            _cboSyncChannel.SelectedIndexChanged += (s, e) => UpdateChannelFields();
            syncTbl.Controls.Add(_cboSyncChannel, 1, 2);

            _btnInlineTest = UiTheme.CreateButton("🔗 测试", 0, 0, 62, 24, UiTheme.PrimarySoft, UiTheme.Primary, true);
            _btnInlineTest.Dock = DockStyle.Fill;
            _btnInlineTest.Margin = new Padding(0, 2, 0, 2);
            _btnInlineTest.Click += (s, e) => RunTestCurrentChannel(null);
            syncTbl.Controls.Add(_btnInlineTest, 2, 2);

            // WebDAV 多服务商预设切换行（仅当渠道 = WebDAV 时显示，支持同时保存坚果云 + InfiniCLOUD + Alist 等多套独立凭据）
            _lblWdPresetRow = new Label { Dock = DockStyle.Fill, Text = "WebDAV 服务:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboWdPreset = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(0, 3, 0, 3) };
            PopulateWebDavPresetCombo();
            _cboWdPreset.SelectedIndexChanged += OnWebDavPresetChanged;
            syncTbl.Controls.Add(_lblWdPresetRow, 0, 3);
            syncTbl.Controls.Add(_cboWdPreset, 1, 3);
            syncTbl.SetColumnSpan(_cboWdPreset, 2);

            _syncTbl = syncTbl;
            _lblTargetRow = new Label { Dock = DockStyle.Fill, Text = "目标地址:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            syncTbl.Controls.Add(_lblTargetRow, 0, 4);
            _txtSyncTarget = new TextBox { Dock = DockStyle.Fill, Margin = new Padding(0, 3, 4, 3) };
            syncTbl.Controls.Add(_txtSyncTarget, 1, 4);
            _btnToggleBrokerVis = UiTheme.CreateButton("👁 显示", 0, 0, 62, 24, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnToggleBrokerVis.Dock = DockStyle.Fill;
            _btnToggleBrokerVis.Margin = new Padding(0, 2, 0, 2);
            _btnToggleBrokerVis.Visible = false;
            _btnToggleBrokerVis.Click += (s, e) =>
            {
                _showBrokerPlain = !_showBrokerPlain;
                _txtSyncTarget.UseSystemPasswordChar = !_showBrokerPlain;
                _btnToggleBrokerVis.Text = _showBrokerPlain ? "🙈 隐藏" : "👁 显示";
            };
            syncTbl.Controls.Add(_btnToggleBrokerVis, 2, 4);

            var credInit = CloudAccountStore.Load();
            _lblCredRow = new Label { Dock = DockStyle.Fill, Text = "账号/凭据:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            syncTbl.Controls.Add(_lblCredRow, 0, 5);

            var credContainer = new Panel { Dock = DockStyle.Fill, Height = 28, Margin = new Padding(0, 2, 0, 2) };
            _wdSplit = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
            _wdSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            _wdSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            _txtWebDavUser = new TextBox { Dock = DockStyle.Fill, Text = _hubCfg.WebDavUser ?? "", Margin = new Padding(0, 0, 4, 0) };
            UiTheme.SetPlaceholder(_txtWebDavUser, "账号");
            _txtWebDavPass = new TextBox { Dock = DockStyle.Fill, UseSystemPasswordChar = true, Text = credInit.WebDavPassword ?? "", Margin = new Padding(4, 0, 0, 0) };
            UiTheme.SetPlaceholder(_txtWebDavPass, "应用密码（DPAPI加密）");
            _wdSplit.Controls.Add(_txtWebDavUser, 0, 0);
            _wdSplit.Controls.Add(_txtWebDavPass, 1, 0);

            _oauthRow = new Panel { Dock = DockStyle.Fill, Visible = false };
            _lblOAuthState = new Label { Dock = DockStyle.Fill, Font = UiTheme.FontRegular(8.4F), ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft, Text = "未绑定账号", AutoEllipsis = true };
            _btnOAuthDirect = UiTheme.CreateButton("⚡ 直连(免域)", 0, 1, 100, 26, UiTheme.TealSoft, UiTheme.Teal, true);
            _btnOAuthDirect.Dock = DockStyle.Right;
            _btnOAuthDirect.Click += OnOAuthDirectClick;
            _btnOAuthLogin = UiTheme.CreateButton("🔑 中转登录", 0, 1, 96, 26, UiTheme.PrimarySoft, UiTheme.Primary, true);
            _btnOAuthLogin.Dock = DockStyle.Right;
            _btnOAuthLogin.Click += OnOAuthLoginClick;
            _btnOAuthUnbind = UiTheme.CreateButton("解绑", 0, 1, 52, 26, UiTheme.DangerSoft, UiTheme.Danger, false);
            _btnOAuthUnbind.Dock = DockStyle.Right;
            _btnOAuthUnbind.Click += OnOAuthUnbindClick;
            _oauthRow.Controls.Add(_lblOAuthState);
            _oauthRow.Controls.Add(_btnOAuthDirect);
            _oauthRow.Controls.Add(_btnOAuthLogin);
            _oauthRow.Controls.Add(_btnOAuthUnbind);

            credContainer.Controls.Add(_wdSplit);
            credContainer.Controls.Add(_oauthRow);
            syncTbl.Controls.Add(credContainer, 1, 5);
            syncTbl.SetColumnSpan(credContainer, 2);

            syncTbl.Controls.Add(new Label { Dock = DockStyle.Fill, Text = "加密口令:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft }, 0, 6);
            _txtSyncPwd = new TextBox { Dock = DockStyle.Fill, UseSystemPasswordChar = true, Text = credInit.SyncPassphrase ?? "", Margin = new Padding(0, 3, 0, 3) };
            UiTheme.SetPlaceholder(_txtSyncPwd, "PBKDF2-SHA256 加密全部配置与密钥（DPAPI 本机记住）");
            syncTbl.Controls.Add(_txtSyncPwd, 1, 6);
            syncTbl.SetColumnSpan(_txtSyncPwd, 2);

            // V2rayN 可选扩展行：仅勾选「顺带 V2rayN」时显示，避免默认占位与文字截断
            _lblV2DirRow = new Label { Dock = DockStyle.Fill, Text = "V2rayN 目录:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _pnlV2DirRow = new Panel { Dock = DockStyle.Fill, Height = 28, Margin = new Padding(0, 2, 0, 2) };
            _txtV2Dir = new TextBox { Dock = DockStyle.Fill, Text = _hubCfg.V2rayNDir ?? "", Margin = new Padding(0, 2, 4, 2) };
            var btnPickV2 = UiTheme.CreateButton("浏览", 0, 1, 54, 24, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnPickV2.Dock = DockStyle.Right;
            btnPickV2.Click += (s, e) =>
            {
                string d = FolderPicker.PickFolder("选择 V2rayN 根目录（包含 guiConfigs）");
                if (!string.IsNullOrEmpty(d)) _txtV2Dir.Text = d;
            };
            _pnlV2DirRow.Controls.Add(_txtV2Dir);
            _pnlV2DirRow.Controls.Add(btnPickV2);
            syncTbl.Controls.Add(_lblV2DirRow, 0, 7);
            syncTbl.Controls.Add(_pnlV2DirRow, 1, 7);
            syncTbl.SetColumnSpan(_pnlV2DirRow, 2);

            _chkCloseV2OnRestore = new CheckBox
            {
                Dock = DockStyle.Fill,
                Height = 24,
                Checked = true,
                Text = "还原 V2rayN 前自动关闭运行中进程（防止库锁死）"
            };
            syncTbl.Controls.Add(_chkCloseV2OnRestore, 0, 8);
            syncTbl.SetColumnSpan(_chkCloseV2OnRestore, 3);

            var syncBtnSplit = new TableLayoutPanel { Dock = DockStyle.Fill, Height = 38, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 4, 0, 4) };
            syncBtnSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 36F));
            syncBtnSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 32F));
            syncBtnSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 32F));

            _btnSyncPush = UiTheme.CreateButton("⬆ 加密备份", 0, 0, 110, 32, UiTheme.Primary, Color.White, true);
            _btnSyncPush.Dock = DockStyle.Fill;
            _btnSyncPush.Margin = new Padding(0, 0, 3, 0);
            _btnSyncPush.Click += OnSyncPush;

            _btnBackupList = UiTheme.CreateButton("📋 备份列表", 0, 0, 100, 32, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnBackupList.Dock = DockStyle.Fill;
            _btnBackupList.Margin = new Padding(3, 0, 3, 0);
            _btnBackupList.Click += OnOpenBackupListClick;

            _btnSyncPull = UiTheme.CreateButton("⬇ 还原最新", 0, 0, 100, 32, UiTheme.Success, Color.White, true);
            _btnSyncPull.Dock = DockStyle.Fill;
            _btnSyncPull.Margin = new Padding(3, 0, 0, 0);
            _btnSyncPull.Click += OnSyncPull;

            syncBtnSplit.Controls.Add(_btnSyncPush, 0, 0);
            syncBtnSplit.Controls.Add(_btnBackupList, 1, 0);
            syncBtnSplit.Controls.Add(_btnSyncPull, 2, 0);
            syncTbl.Controls.Add(syncBtnSplit, 0, 9);
            syncTbl.SetColumnSpan(syncBtnSplit, 3);

            _lblSyncStatus = new Label
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                MaximumSize = new Size(_compactMode ? 420 : 640, 0),
                Font = UiTheme.FontRegular(8.1F),
                ForeColor = UiTheme.TextSub,
                Padding = new Padding(0, 3, 0, 0),
                Text = "• 支持同时保存多套 WebDAV（InfiniCLOUD + 坚果云 + Alist）与多云商 S3 档案，切换服务商自动独立记忆账号密码。"
            };
            syncTbl.Resize += (s, e) =>
            {
                int w = Math.Max(260, syncTbl.ClientSize.Width - 12);
                _lblSyncStatus.MaximumSize = new Size(w, 0);
                scopeFlow.MaximumSize = new Size(w, 0);
            };
            syncTbl.Controls.Add(_lblSyncStatus, 0, 10);
            syncTbl.SetColumnSpan(_lblSyncStatus, 3);

            Controls.Add(syncTbl);
            UpdateChannelFields();
            UpdateV2Visibility();
        }

        void PopulateWebDavPresetCombo()
        {
            if (_cboWdPreset == null) return;
            _suppressWdPresetEvent = true;
            try
            {
                _cboWdPreset.Items.Clear();
                int selIdx = 0;
                for (int i = 0; i < WebDavPresets.All.Length; i++)
                {
                    var pre = WebDavPresets.All[i];
                    WebDavProfile draft;
                    bool ready = _wdDrafts.TryGetValue(pre.Id, out draft) && draft != null && draft.IsConfigured;
                    _cboWdPreset.Items.Add((ready ? "✔ " : "   ") + pre.Title);
                    if (string.Equals(pre.Id, _activeWdId, StringComparison.OrdinalIgnoreCase)) selIdx = i;
                }
                _cboWdPreset.SelectedIndex = selIdx;
            }
            finally { _suppressWdPresetEvent = false; }
        }

        void SnapshotCurrentWebDavDraft()
        {
            if (string.IsNullOrEmpty(_activeWdId) || _txtSyncTarget == null) return;
            if (SelectedChannelKey() != "webdav") return;
            WebDavProfile cur;
            if (!_wdDrafts.TryGetValue(_activeWdId, out cur) || cur == null)
            {
                cur = new WebDavProfile { Id = _activeWdId, Name = WebDavPresets.Get(_activeWdId).ShortName };
                _wdDrafts[_activeWdId] = cur;
            }
            cur.Url = (_txtSyncTarget.Text ?? "").Trim();
            cur.User = (_txtWebDavUser.Text ?? "").Trim();
            cur.Password = _txtWebDavPass.Text ?? "";
        }

        void ApplyActiveWebDavDraftToBoxes()
        {
            var pre = WebDavPresets.Get(_activeWdId);
            WebDavProfile cur;
            if (!_wdDrafts.TryGetValue(_activeWdId, out cur) || cur == null)
            {
                cur = new WebDavProfile { Id = pre.Id, Name = pre.ShortName, Url = pre.DefaultUrl, User = "", Password = "" };
                _wdDrafts[_activeWdId] = cur;
            }
            _txtSyncTarget.Text = string.IsNullOrEmpty(cur.Url) ? pre.DefaultUrl : cur.Url;
            _txtWebDavUser.Text = cur.User ?? "";
            _txtWebDavPass.Text = cur.Password ?? "";
            if (_lblSyncStatus != null)
                _lblSyncStatus.Text = "• " + pre.Hint;
        }

        void OnWebDavPresetChanged(object sender, EventArgs e)
        {
            if (_suppressWdPresetEvent) return;
            SnapshotCurrentWebDavDraft();
            int idx = Math.Max(0, Math.Min(WebDavPresets.All.Length - 1, _cboWdPreset.SelectedIndex));
            _activeWdId = WebDavPresets.All[idx].Id;
            ApplyActiveWebDavDraftToBoxes();
            PopulateWebDavPresetCombo();
        }

        public void RefreshState()
        {
            _hubCfg = ProxyHubConfig.Load();
            InitWebDavDrafts();
            PopulateWebDavPresetCombo();
            SelectChannelInCombo((_hubCfg.SyncChannel ?? "s3").ToLowerInvariant());
            var cred = CloudAccountStore.Load();
            _txtSyncPwd.Text = cred.SyncPassphrase ?? "";
            UpdateChannelFields();
            UpdateV2Visibility();
        }

        void SelectChannelInCombo(string sc)
        {
            int idx = 0;
            if (sc == "webdav") idx = 1;
            else if (sc == "onedrive") idx = 2;
            else if (sc == "gdrive") idx = 3;
            else if (sc == "baidu") idx = 4;
            else if (sc == "dropbox") idx = 5;
            else if (sc == "local") idx = 6;
            _cboSyncChannel.SelectedIndex = idx;
        }

        string SelectedChannelKey()
        {
            switch (_cboSyncChannel.SelectedIndex)
            {
                case 1: return "webdav";
                case 2: return "onedrive";
                case 3: return "gdrive";
                case 4: return "baidu";
                case 5: return "dropbox";
                case 6: return "local";
                default: return "s3";
            }
        }

        void UpdateV2Visibility()
        {
            bool showV2 = _chkScopeV2rayN.Checked;
            _lblV2DirRow.Visible = showV2;
            _pnlV2DirRow.Visible = showV2;
            _chkCloseV2OnRestore.Visible = showV2;
        }

        static bool IsOAuthChannelKey(string k)
        {
            return k == "onedrive" || k == "gdrive" || k == "baidu" || k == "dropbox";
        }

        string _lastChannelKey = "";

        void UpdateChannelFields()
        {
            if (_lastChannelKey == "webdav")
                SnapshotCurrentWebDavDraft();
            else if (IsOAuthChannelKey(_lastChannelKey) && _txtSyncTarget != null)
                _brokerDrafts[_lastChannelKey] = (_txtSyncTarget.Text ?? "").Trim();

            string ch = SelectedChannelKey();
            bool channelChanged = !string.IsNullOrEmpty(_lastChannelKey) && !string.Equals(_lastChannelKey, ch, StringComparison.OrdinalIgnoreCase);
            _lastChannelKey = ch;
            bool isOAuth = IsOAuthChannelKey(ch);
            bool isWd = (ch == "webdav");
            _wdSplit.Visible = !isOAuth;
            _oauthRow.Visible = isOAuth;
            if (_lblWdPresetRow != null) _lblWdPresetRow.Visible = isWd;
            if (_cboWdPreset != null) _cboWdPreset.Visible = isWd;
            if (_btnToggleBrokerVis != null && _syncTbl != null)
            {
                _btnToggleBrokerVis.Visible = isOAuth;
                _syncTbl.SetColumnSpan(_txtSyncTarget, isOAuth ? 1 : 2);
            }

            if (ch == "s3")
            {
                _lblTargetRow.Text = "S3 目录前缀:";
                _txtSyncTarget.UseSystemPasswordChar = false;
                _txtSyncTarget.Text = V2rayNSyncEngine.S3BackupPrefix;
                _txtSyncTarget.ReadOnly = true;
                _lblCredRow.Text = "WebDAV 凭据:";
                _txtWebDavUser.Enabled = false;
                _txtWebDavPass.Enabled = false;
                if (channelChanged && _lblSyncStatus != null)
                {
                    _lblSyncStatus.ForeColor = UiTheme.TextSub;
                    _lblSyncStatus.Text = "• 当前渠道：S3 对象存储（复用「☁ 云分享 (S3)」已配置的存储桶与密钥）。";
                }
            }
            else if (ch == "webdav")
            {
                _lblTargetRow.Text = "WebDAV 地址:";
                _txtSyncTarget.UseSystemPasswordChar = false;
                _txtSyncTarget.ReadOnly = false;
                _lblCredRow.Text = "WebDAV 凭据:";
                _txtWebDavUser.Enabled = true;
                _txtWebDavPass.Enabled = true;
                PopulateWebDavPresetCombo();
                ApplyActiveWebDavDraftToBoxes();
            }
            else if (isOAuth)
            {
                bool canDirect = CloudAuthClient.SupportsDirectLoopbackOAuth(ch);
                string provLabel = CloudAuthClient.GetProviderLabel(ch);
                _lblTargetRow.Text = "Auth 中转:";
                _txtSyncTarget.ReadOnly = false;
                _txtSyncTarget.UseSystemPasswordChar = !_showBrokerPlain;
                if (_btnToggleBrokerVis != null) _btnToggleBrokerVis.Text = _showBrokerPlain ? "🙈 隐藏" : "👁 显示";

                string brokerVal;
                if (!_brokerDrafts.TryGetValue(ch, out brokerVal))
                {
                    brokerVal = CloudAccountStore.GetBrokerUrl(ch);
                    _brokerDrafts[ch] = brokerVal;
                }
                _txtSyncTarget.Text = brokerVal ?? "";
                UiTheme.SetPlaceholder(_txtSyncTarget, canDirect
                    ? ("可选：填 " + provLabel + " 专属 Auth 中转地址；留空可点「⚡ 直连(免域)」")
                    : ("填写 " + provLabel + " 专属 Auth Broker HTTPS 地址（右侧可切换显示）"));

                _lblCredRow.Text = "账号状态:";
                _btnOAuthDirect.Visible = canDirect;
                var prof = CloudAccountStore.GetProfile(ch);
                if (prof != null && prof.IsBound)
                {
                    _lblOAuthState.ForeColor = UiTheme.Success;
                    string modeTag = prof.IsDirectMode ? " [直连]" : " [中转]";
                    _lblOAuthState.Text = "✔ " + provLabel + "：" + (prof.AccountLabel ?? "已绑定") + modeTag;
                    _btnOAuthLogin.Text = "中转重登";
                    _btnOAuthUnbind.Visible = true;
                }
                else
                {
                    _lblOAuthState.ForeColor = UiTheme.TextSub;
                    _lblOAuthState.Text = "○ 未绑定 " + provLabel;
                    _btnOAuthLogin.Text = canDirect ? "🔑 中转登录" : "🔑 登录绑定";
                    _btnOAuthUnbind.Visible = false;
                }
                if (channelChanged && _lblSyncStatus != null)
                {
                    _lblSyncStatus.ForeColor = UiTheme.TextSub;
                    _lblSyncStatus.Text = (prof != null && prof.IsBound)
                        ? ("• 当前渠道：" + provLabel + "（已绑定 " + (prof.AccountLabel ?? "") + "），各网盘 Auth 中转地址已独立记忆。")
                        : ("• 当前渠道：" + provLabel + "（尚未绑定，可点「⚡ 直连(免域)」或填写专属 Auth 中转地址后点「🔑 中转登录」）。");
                }
            }
            else
            {
                _lblTargetRow.Text = "本地路径:";
                _txtSyncTarget.UseSystemPasswordChar = false;
                _txtSyncTarget.ReadOnly = false;
                _txtSyncTarget.Text = _hubCfg.LocalSyncFile ?? "";
                _lblCredRow.Text = "WebDAV 凭据:";
                _txtWebDavUser.Enabled = false;
                _txtWebDavPass.Enabled = false;
                if (channelChanged && _lblSyncStatus != null)
                {
                    _lblSyncStatus.ForeColor = UiTheme.TextSub;
                    _lblSyncStatus.Text = "• 当前渠道：本地 / 同步盘加密包（.enc）。";
                }
            }
        }

        public void SaveInputs()
        {
            _hubCfg.V2rayNDir = _txtV2Dir.Text.Trim();
            string ch = SelectedChannelKey();
            _hubCfg.SyncChannel = ch;
            if (ch == "webdav")
            {
                SnapshotCurrentWebDavDraft();
                CloudAccountStore.SaveWebDavProfiles(_wdDrafts.Values, _activeWdId, _hubCfg, _txtSyncPwd.Text);
                PopulateWebDavPresetCombo();
            }
            else if (IsOAuthChannelKey(ch))
            {
                _brokerDrafts[ch] = (_txtSyncTarget.Text ?? "").Trim();
                CloudAccountStore.SaveWebDavProfiles(_wdDrafts.Values, _activeWdId, _hubCfg, _txtSyncPwd.Text);
                foreach (var kv in _brokerDrafts)
                    CloudAccountStore.SaveProviderBrokerUrl(kv.Key, kv.Value);
                CloudAccountStore.SaveSyncCredentials(null, null, _txtSyncPwd.Text);
            }
            else if (ch == "local")
            {
                _hubCfg.LocalSyncFile = _txtSyncTarget.Text.Trim();
                CloudAccountStore.SaveWebDavProfiles(_wdDrafts.Values, _activeWdId, _hubCfg, _txtSyncPwd.Text);
            }
            else
            {
                CloudAccountStore.SaveWebDavProfiles(_wdDrafts.Values, _activeWdId, _hubCfg, _txtSyncPwd.Text);
            }
            _hubCfg.Save();
        }

        public void RunTestCurrentChannel(Action<bool, string> onDone)
        {
            SaveInputs();
            string ch = SelectedChannelKey();
            string wdId = _activeWdId;
            string wdUrl = ch == "webdav" ? _txtSyncTarget.Text.Trim() : _hubCfg.WebDavUrl;
            string wdUser = ch == "webdav" ? _txtWebDavUser.Text.Trim() : _hubCfg.WebDavUser;
            string wdPass = ch == "webdav" ? _txtWebDavPass.Text : CloudAccountStore.Load().WebDavPassword;
            var appCfg = _getAppConfig != null ? _getAppConfig() : AppConfig.LoadUnified();
            var hubSnap = _hubCfg;

            if (_btnInlineTest != null) _btnInlineTest.Enabled = false;
            _lblSyncStatus.ForeColor = UiTheme.Primary;
            _lblSyncStatus.Text = "正在测试连接 " + (ch == "webdav" ? ("WebDAV (" + WebDavPresets.Get(wdId).ShortName + ")") : CloudAuthClient.GetProviderLabel(ch)) + "...";

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string msg = CloudBackupProviders.TestSyncChannelConnection(ch, appCfg, hubSnap, wdId, wdUrl, wdUser, wdPass);
                    SafeUi(() =>
                    {
                        if (_btnInlineTest != null) _btnInlineTest.Enabled = true;
                        _lblSyncStatus.ForeColor = UiTheme.Success;
                        _lblSyncStatus.Text = "✔ " + msg;
                        if (onDone != null) onDone(true, msg);
                    });
                }
                catch (Exception ex)
                {
                    SafeUi(() =>
                    {
                        if (_btnInlineTest != null) _btnInlineTest.Enabled = true;
                        _lblSyncStatus.ForeColor = UiTheme.Danger;
                        _lblSyncStatus.Text = "❌ 连接失败：" + ex.Message;
                        if (onDone != null) onDone(false, ex.Message);
                    });
                }
            });
        }

        SyncScopeOptions ReadSyncScope()
        {
            return new SyncScopeOptions
            {
                IncludeToolboxConfig = _chkScopeToolbox.Checked,
                IncludeAuditDb = _chkScopeAudit.Checked,
                IncludeV2rayN = _chkScopeV2rayN.Checked,
                IncludeSubProbe = _chkScopeSubProbe.Checked
            };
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

        void OnOAuthDirectClick(object sender, EventArgs e)
        {
            SaveInputs();
            string ch = SelectedChannelKey();
            using (var dlg = new DirectOAuthLoginDialog(ch, _hubCfg))
            {
                if (dlg.ShowDialog(FindForm()) == DialogResult.OK && dlg.BoundProfile != null)
                {
                    UpdateChannelFields();
                    _lblSyncStatus.Text = "✔ 已通过原生回环直连绑定 " + CloudAuthClient.GetProviderLabel(ch) + "：" + dlg.BoundProfile.AccountLabel;
                }
            }
        }

        void OnOAuthLoginClick(object sender, EventArgs e)
        {
            SaveInputs();
            string ch = SelectedChannelKey();
            string broker = _txtSyncTarget.Text.Trim();
            if (string.IsNullOrEmpty(broker))
            {
                ModernDialog.Show(FindForm(), "尚未填写 Auth 中转地址",
                    "请先在上方「Auth 中转:」输入框中粘贴你的自建 Auth Broker HTTPS 地址，再点击「🔑 中转登录」。\n\n" +
                    (CloudAuthClient.SupportsDirectLoopbackOAuth(ch)
                        ? "（如果不想使用自建中转，请点击左侧「⚡ 直连(免域)」使用本机 Client ID 直连）"
                        : "（该网盘当前需填写自建 Auth Broker 地址后登录）"),
                    ModernDialogType.Warning);
                _txtSyncTarget.Focus();
                return;
            }
            if (_oauthCts != null) { try { _oauthCts.Cancel(); } catch { } }
            _oauthCts = new CancellationTokenSource();
            var ct = _oauthCts.Token;

            _btnOAuthLogin.Enabled = false;
            _btnOAuthDirect.Enabled = false;
            _lblOAuthState.ForeColor = UiTheme.Primary;
            _lblOAuthState.Text = "请在浏览器完成授权...";
            _lblSyncStatus.Text = "正在打开浏览器授权绑定 " + CloudAuthClient.GetProviderLabel(ch) + "...";

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var prof = CloudAuthClient.LoginWithBroker(ch, broker, _hubCfg, ct, msg => SafeUi(() => _lblSyncStatus.Text = msg));
                    SafeUi(() =>
                    {
                        _btnOAuthLogin.Enabled = true;
                        _btnOAuthDirect.Enabled = true;
                        UpdateChannelFields();
                        _lblSyncStatus.Text = "✔ 已成功绑定 " + CloudAuthClient.GetProviderLabel(ch) + "：" + prof.AccountLabel;
                    });
                }
                catch (Exception ex)
                {
                    SafeUi(() =>
                    {
                        _btnOAuthLogin.Enabled = true;
                        _btnOAuthDirect.Enabled = true;
                        UpdateChannelFields();
                        _lblSyncStatus.Text = "❌ 绑定失败：" + ex.Message;
                        ModernDialog.Show(FindForm(), "账号绑定失败", ex.Message, ModernDialogType.Error);
                    });
                }
            });
        }

        void OnOAuthUnbindClick(object sender, EventArgs e)
        {
            string ch = SelectedChannelKey();
            if (MessageBox.Show("确定解绑当前 " + CloudAuthClient.GetProviderLabel(ch) + " 账号吗？", "解绑确认",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            var existingDirect = CloudAccountStore.GetDirectApp(ch);
            CloudAccountStore.RemoveProfile(ch);
            if (existingDirect != null && !string.IsNullOrEmpty(existingDirect.ClientId))
            {
                if (MessageBox.Show("检测到本机还保存了该渠道的「直连 Client ID / Secret」，是否一并清除？", "清除直连凭据",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    CloudAccountStore.SaveDirectApp(ch, "", "");
                }
            }
            UpdateChannelFields();
            _lblSyncStatus.Text = "已解绑 " + CloudAuthClient.GetProviderLabel(ch);
        }

        void SetButtonsBusy(bool busy)
        {
            _btnSyncPush.Enabled = !busy;
            _btnBackupList.Enabled = !busy;
            _btnSyncPull.Enabled = !busy;
        }

        void OnSyncPush(object sender, EventArgs e)
        {
            SaveInputs();
            string pwd = _txtSyncPwd.Text;
            string wdPass = _txtWebDavPass.Text;
            var scope = ReadSyncScope();
            var appCfg = _getAppConfig != null ? _getAppConfig() : AppConfig.LoadUnified();
            SetButtonsBusy(true);
            _lblSyncStatus.Text = "正在执行无锁快照、PBKDF2 加密并上传...";

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string msg;
                    V2rayNSyncEngine.PushBackup(appCfg, _hubCfg, pwd, wdPass, scope, out msg);
                    SafeUi(() =>
                    {
                        SetButtonsBusy(false);
                        _lblSyncStatus.Text = "✅ " + msg;
                        ModernDialog.Show(FindForm(), "配置加密同步成功", msg, ModernDialogType.Success);
                    });
                }
                catch (Exception ex)
                {
                    SafeUi(() =>
                    {
                        SetButtonsBusy(false);
                        _lblSyncStatus.Text = "❌ 备份失败：" + ex.Message;
                        ModernDialog.Show(FindForm(), "备份失败", ex.Message, ModernDialogType.Error);
                    });
                }
            });
        }

        void OnSyncPull(object sender, EventArgs e)
        {
            SaveInputs();
            string pwd = _txtSyncPwd.Text;
            string wdPass = _txtWebDavPass.Text;
            bool closeV2 = _chkCloseV2OnRestore.Checked;
            var scope = ReadSyncScope();
            var appCfg = _getAppConfig != null ? _getAppConfig() : AppConfig.LoadUnified();
            SetButtonsBusy(true);
            _lblSyncStatus.Text = "正在拉取密文、校验 MAC 并还原配置...";

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string msg;
                    V2rayNSyncEngine.PullAndRestore(appCfg, _hubCfg, pwd, wdPass, scope, closeV2, out msg);
                    SafeUi(() =>
                    {
                        SetButtonsBusy(false);
                        _lblSyncStatus.Text = "✅ " + msg;
                        if (_onAfterRestore != null) _onAfterRestore();
                        ModernDialog.Show(FindForm(), "配置还原成功", msg, ModernDialogType.Success);
                    });
                }
                catch (Exception ex)
                {
                    SafeUi(() =>
                    {
                        SetButtonsBusy(false);
                        _lblSyncStatus.Text = "❌ 还原失败：" + ex.Message;
                        ModernDialog.Show(FindForm(), "还原失败", ex.Message, ModernDialogType.Error);
                    });
                }
            });
        }

        void OnOpenBackupListClick(object sender, EventArgs e)
        {
            SaveInputs();
            string pwd = _txtSyncPwd.Text;
            string wdPass = _txtWebDavPass.Text;
            bool closeV2 = _chkCloseV2OnRestore.Checked;
            var scope = ReadSyncScope();
            var appCfg = _getAppConfig != null ? _getAppConfig() : AppConfig.LoadUnified();
            string ch = SelectedChannelKey();

            using (var dlg = new Form
            {
                Text = "📋 云端备份版本列表 — " + CloudAuthClient.GetProviderLabel(ch),
                Size = new Size(640, 420),
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false
            })
            {
                UiTheme.ApplyFormBase(dlg);
                var lv = new DoubleBufferedListView
                {
                    Location = new Point(12, 12),
                    Size = new Size(600, 310),
                    View = View.Details,
                    FullRowSelect = true,
                    GridLines = true,
                    BackColor = Color.White,
                    BorderStyle = BorderStyle.FixedSingle
                };
                lv.Columns.Add("备份文件名", 320, HorizontalAlignment.Left);
                lv.Columns.Add("大小", 96, HorizontalAlignment.Right);
                lv.Columns.Add("上传时间", 168, HorizontalAlignment.Center);

                var lblMsg = new Label { Location = new Point(12, 332), Size = new Size(270, 28), Font = UiTheme.FontRegular(8.4F), ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft, Text = "正在读取云端备份列表..." };
                var bRefresh = UiTheme.CreateButton("🔄 刷新", 290, 330, 84, 32, UiTheme.BtnNeutral, UiTheme.TextMain, false);
                var bDelete = UiTheme.CreateButton("🗑 删除", 382, 330, 96, 32, UiTheme.DangerSoft, UiTheme.Danger, false);
                var bRestore = UiTheme.CreateButton("⬇ 恢复此版本", 486, 330, 126, 32, UiTheme.Success, Color.White, true);
                bDelete.Enabled = false; bRestore.Enabled = false;
                lv.SelectedIndexChanged += (s2, e2) => { bool has = lv.SelectedItems.Count > 0; bDelete.Enabled = has; bRestore.Enabled = has; };

                Action loadList = () =>
                {
                    bRefresh.Enabled = false; bDelete.Enabled = false; bRestore.Enabled = false;
                    lblMsg.Text = "正在获取备份列表...";
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            var entries = V2rayNSyncEngine.ListBackups(appCfg, _hubCfg, wdPass);
                            if (dlg.IsDisposed || !dlg.IsHandleCreated) return;
                            dlg.BeginInvoke((Action)(() =>
                            {
                                lv.BeginUpdate();
                                lv.Items.Clear();
                                foreach (var en in entries)
                                {
                                    var li = new ListViewItem(en.Name) { Tag = en };
                                    li.SubItems.Add(FormatUtil.FormatBytes(en.Size));
                                    li.SubItems.Add(en.UploadedAt ?? "--");
                                    lv.Items.Add(li);
                                }
                                lv.EndUpdate();
                                bRefresh.Enabled = true;
                                lblMsg.Text = string.Format("共 {0} 个云端备份版本", entries.Count);
                            }));
                        }
                        catch (Exception ex)
                        {
                            if (!dlg.IsDisposed && dlg.IsHandleCreated)
                                dlg.BeginInvoke((Action)(() => { bRefresh.Enabled = true; lblMsg.Text = "读取失败：" + ex.Message; }));
                        }
                    });
                };

                bRefresh.Click += (s2, e2) => loadList();
                bDelete.Click += (s2, e2) =>
                {
                    if (lv.SelectedItems.Count == 0) return;
                    var en = lv.SelectedItems[0].Tag as CloudBackupEntry;
                    if (en == null) return;
                    if (MessageBox.Show("确定永久删除云端备份「" + en.Name + "」吗？", "删除备份确认", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                    bDelete.Enabled = false;
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            V2rayNSyncEngine.DeleteBackup(appCfg, _hubCfg, wdPass, en);
                            if (!dlg.IsDisposed && dlg.IsHandleCreated) dlg.BeginInvoke(loadList);
                        }
                        catch (Exception ex)
                        {
                            if (!dlg.IsDisposed && dlg.IsHandleCreated) dlg.BeginInvoke((Action)(() => ModernDialog.Show(dlg, "删除失败", ex.Message, ModernDialogType.Error)));
                        }
                    });
                };
                bRestore.Click += (s2, e2) =>
                {
                    if (lv.SelectedItems.Count == 0) return;
                    var en = lv.SelectedItems[0].Tag as CloudBackupEntry;
                    if (en == null) return;
                    if (string.IsNullOrEmpty(pwd)) { ModernDialog.Show(dlg, "缺少解密口令", "请先填写加密口令再恢复。", ModernDialogType.Warning); return; }
                    bRestore.Enabled = false; bDelete.Enabled = false;
                    lblMsg.Text = "正在下载解密并还原：" + en.Name + "...";
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            string msg;
                            V2rayNSyncEngine.PullAndRestoreEntry(appCfg, _hubCfg, pwd, wdPass, en, scope, closeV2, out msg);
                            if (!dlg.IsDisposed && dlg.IsHandleCreated)
                                dlg.BeginInvoke((Action)(() =>
                                {
                                    ModernDialog.Show(dlg, "配置还原成功", msg, ModernDialogType.Success);
                                    _lblSyncStatus.Text = "✅ " + msg;
                                    if (_onAfterRestore != null) _onAfterRestore();
                                    dlg.Close();
                                }));
                        }
                        catch (Exception ex)
                        {
                            if (!dlg.IsDisposed && dlg.IsHandleCreated)
                                dlg.BeginInvoke((Action)(() =>
                                {
                                    bRestore.Enabled = true; bDelete.Enabled = true;
                                    lblMsg.Text = "还原失败：" + ex.Message;
                                    ModernDialog.Show(dlg, "还原失败", ex.Message, ModernDialogType.Error);
                                }));
                        }
                    });
                };

                dlg.Controls.AddRange(new Control[] { lv, lblMsg, bRefresh, bDelete, bRestore });
                dlg.Shown += (s2, e2) => loadList();
                dlg.ShowDialog(FindForm());
            }
        }
    }

    // ---------------------------------------------------------------- 原生桌面 OAuth 直连授权向导（零域名、零 CF Worker、127.0.0.1 回环 + PKCE）
    internal class DirectOAuthLoginDialog : Form
    {
        readonly string _provider;
        readonly ProxyHubConfig _hubCfg;
        TextBox _txtClientId, _txtClientSecret;
        Label _lblStatus;
        Button _btnGo, _btnCancel;
        CancellationTokenSource _cts;

        public CloudOAuthProfile BoundProfile { get; private set; }

        public DirectOAuthLoginDialog(string provider, ProxyHubConfig hubCfg)
        {
            _provider = (provider ?? "gdrive").ToLowerInvariant();
            _hubCfg = hubCfg ?? ProxyHubConfig.Load();
            BuildUi();
        }

        void BuildUi()
        {
            UiTheme.ApplyFormBase(this);
            string label = CloudAuthClient.GetProviderLabel(_provider);
            Text = "⚡ " + label + " 原生桌面直连授权（零域名 · 免自建服务器 · PKCE）";
            ClientSize = new Size(560, 356);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            FormClosing += (s, e) => { if (_cts != null) { try { _cts.Cancel(); } catch { } } };

            var existing = CloudAccountStore.GetDirectApp(_provider);
            bool needSecret = (_provider == "gdrive");
            string consoleUrl = _provider == "gdrive"
                ? "https://console.cloud.google.com/apis/credentials"
                : (_provider == "onedrive"
                    ? "https://portal.azure.com/#view/Microsoft_AAD_RegisteredApps/ApplicationsListBlade"
                    : "https://www.dropbox.com/developers/apps");

            string guideText = _provider == "gdrive"
                ? "免域名 3 步获取桌面凭据（只需配一次，永久有效）：\r\n" +
                  "1. 打开 Google Cloud → 启用「Google Drive API」→ 凭据 → 创建「桌面应用 (Desktop app)」OAuth 客户端（无需填回调域名）；\r\n" +
                  "2. OAuth 同意屏幕选「外部」，仅保留非敏感权限 drive.file，点「发布应用 (Publish App)」即可免审核且避免 7 天过期；\r\n" +
                  "3. 将获得的 Client ID 与 Client Secret 填到下方（本机 Win32 DPAPI 加密保存），点击直连授权即可。"
                : (_provider == "onedrive"
                    ? "免域名 3 步获取 OneDrive 桌面应用 Client ID（完全不需要 Client Secret）：\r\n" +
                      "1. 注册 Azure 免费账户拿 Entra 租户（绑卡验证、不升级不扣费）→ 应用注册 → 新建注册（账户类型含个人 Microsoft 账户）；\r\n" +
                      "2. Authentication 添加重定向 URI：移动和桌面应用程序，自定义填 http://localhost/callback（只勾 http://localhost 会报错）；API 权限加 Files.ReadWrite.AppFolder；\r\n" +
                      "3. 复制「应用程序(客户端) ID」填到下方即可直连登录。"
                    : "免域名 2 步获取 Dropbox App Key（PKCE 免 Secret）：\r\n" +
                      "1. 打开 Dropbox App Console 创建 Scoped App，在 Redirect URIs 添加 http://127.0.0.1（或本地回调）；\r\n" +
                      "2. 复制 App Key 填到下方 Client ID 即可直连授权。");

            var lblGuide = new Label
            {
                Location = new Point(16, 14), Size = new Size(528, 108),
                BackColor = Color.FromArgb(245, 248, 252), BorderStyle = BorderStyle.FixedSingle,
                Padding = new Padding(10, 8, 10, 8), Font = UiTheme.FontRegular(8.4F), ForeColor = UiTheme.TextMain,
                Text = guideText
            };

            var btnConsole = UiTheme.CreateButton("🌐 打开官方申请页面", 16, 130, 166, 28, UiTheme.PrimarySoft, UiTheme.Primary, true);
            btnConsole.Click += (s, e) => { try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(consoleUrl) { UseShellExecute = true }); } catch { } };

            var l1 = new Label { Location = new Point(16, 170), Size = new Size(106, 22), Text = "Client ID:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtClientId = new TextBox { Location = new Point(126, 168), Size = new Size(418, 24), Text = existing != null ? (existing.ClientId ?? "") : "" };
            UiTheme.SetPlaceholder(_txtClientId, _provider == "gdrive" ? "xxx.apps.googleusercontent.com" : "填写应用 Client ID");

            var l2 = new Label { Location = new Point(16, 206), Size = new Size(106, 22), Text = needSecret ? "Client Secret:" : "Secret (可选):", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtClientSecret = new TextBox { Location = new Point(126, 204), Size = new Size(418, 24), UseSystemPasswordChar = true, Text = existing != null ? (existing.ClientSecret ?? "") : "" };
            UiTheme.SetPlaceholder(_txtClientSecret, needSecret ? "Google 桌面应用 Client Secret（本机 DPAPI 加密）" : "OneDrive / Dropbox PKCE 直连留空即可");

            _lblStatus = new Label
            {
                Location = new Point(16, 244), Size = new Size(528, 44),
                Font = UiTheme.FontRegular(8.4F), ForeColor = UiTheme.Teal,
                Text = "原理：授权时仅在本机 127.0.0.1 临时监听随机回环端口（免管理员、不弹防火墙），拿码后立即关闭并直连官方换取令牌。"
            };

            var btnClear = UiTheme.CreateButton("🗑 清空已存凭据", 16, 304, 126, 34, UiTheme.DangerSoft, UiTheme.Danger, false);
            btnClear.Click += (s, e) =>
            {
                _txtClientId.Text = "";
                _txtClientSecret.Text = "";
                CloudAccountStore.SaveDirectApp(_provider, "", "");
                _lblStatus.ForeColor = UiTheme.TextSub;
                _lblStatus.Text = "✔ 已清空本机保存的直连 Client ID 与 Client Secret。";
            };

            _btnCancel = UiTheme.CreateButton("取消", 274, 304, 84, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnCancel.Click += (s, e) => { if (_cts != null) { try { _cts.Cancel(); } catch { } } DialogResult = DialogResult.Cancel; Close(); };

            _btnGo = UiTheme.CreateButton("🚀 打开浏览器直连授权", 366, 304, 178, 34, UiTheme.Primary, Color.White, true);
            _btnGo.Click += OnGoClick;

            Controls.AddRange(new Control[] { lblGuide, btnConsole, l1, _txtClientId, l2, _txtClientSecret, _lblStatus, btnClear, _btnCancel, _btnGo });
        }

        void OnGoClick(object sender, EventArgs e)
        {
            string cid = (_txtClientId.Text ?? "").Trim();
            string csec = (_txtClientSecret.Text ?? "").Trim();
            if (string.IsNullOrEmpty(cid))
            {
                ModernDialog.Show(this, "缺少 Client ID", "请先填写桌面应用 Client ID。", ModernDialogType.Warning);
                return;
            }
            if (_provider == "gdrive" && string.IsNullOrEmpty(csec))
            {
                ModernDialog.Show(this, "提示", "Google 桌面应用换取令牌通常需要同时填写 Client Secret。", ModernDialogType.Warning);
                return;
            }

            _btnGo.Enabled = false;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _lblStatus.ForeColor = UiTheme.Primary;
            _lblStatus.Text = "正在启动本机 127.0.0.1 回环回调并打开浏览器...";

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var prof = CloudAuthClient.LoginDirectLoopbackPkce(_provider, cid, csec, _hubCfg, ct, msg =>
                    {
                        if (!IsDisposed && IsHandleCreated) BeginInvoke((Action)(() => _lblStatus.Text = msg));
                    });
                    BoundProfile = prof;
                    if (!IsDisposed && IsHandleCreated)
                    {
                        BeginInvoke((Action)(() =>
                        {
                            DialogResult = DialogResult.OK;
                            Close();
                        }));
                    }
                }
                catch (Exception ex)
                {
                    if (!IsDisposed && IsHandleCreated)
                    {
                        BeginInvoke((Action)(() =>
                        {
                            _btnGo.Enabled = true;
                            _lblStatus.ForeColor = UiTheme.Danger;
                            _lblStatus.Text = "❌ 授权失败：" + ex.Message;
                        }));
                    }
                }
            });
        }
    }
}
