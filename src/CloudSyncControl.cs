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
        CheckBox _chkScopeToolbox, _chkScopeAudit, _chkScopeV2rayN, _chkScopeSubProbe;
        Label _lblV2DirRow;
        Panel _pnlV2DirRow;
        TextBox _txtV2Dir;
        ComboBox _cboSyncChannel;
        Label _lblTargetRow, _lblCredRow;
        TextBox _txtSyncTarget;
        TableLayoutPanel _wdSplit;
        Panel _oauthRow;
        Label _lblOAuthState;
        Button _btnOAuthLogin, _btnOAuthUnbind;
        TextBox _txtWebDavUser, _txtWebDavPass, _txtSyncPwd;
        CheckBox _chkCloseV2OnRestore;
        Label _lblSyncStatus;
        Button _btnSyncPush, _btnBackupList, _btnSyncPull;
        CancellationTokenSource _oauthCts;

        public CloudSyncControl(Func<AppConfig> getAppConfig, Action onAfterRestore, bool compactMode)
        {
            _getAppConfig = getAppConfig;
            _onAfterRestore = onAfterRestore;
            _compactMode = compactMode;
            _hubCfg = ProxyHubConfig.Load();

            DoubleBuffered = true;
            BackColor = UiTheme.CardBg;
            BuildUi();
        }

        void BuildUi()
        {
            var syncTbl = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 3,
                RowCount = 10,
                BackColor = UiTheme.CardBg,
                Padding = _compactMode ? new Padding(0) : new Padding(4)
            };
            syncTbl.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 88F));
            syncTbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            syncTbl.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 60F));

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
            _cboSyncChannel = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(0, 3, 0, 3) };
            _cboSyncChannel.Items.AddRange(new object[]
            {
                "S3 对象存储（复用设置 / Altare / R2 / 甲骨文）",
                "WebDAV（坚果云 / Alist / Nextcloud）",
                "OneDrive（账号登录 · 免翻墙推荐）",
                "Google Drive（账号登录 · 走代理）",
                "百度网盘（账号登录 · 国内直连）",
                "Dropbox（账号登录 · 走代理）",
                "本地 / 同步盘加密包 (.enc)"
            });
            SelectChannelInCombo((_hubCfg.SyncChannel ?? "s3").ToLowerInvariant());
            _cboSyncChannel.SelectedIndexChanged += (s, e) => UpdateChannelFields();
            syncTbl.Controls.Add(_cboSyncChannel, 1, 2);
            syncTbl.SetColumnSpan(_cboSyncChannel, 2);

            _lblTargetRow = new Label { Dock = DockStyle.Fill, Text = "目标地址:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            syncTbl.Controls.Add(_lblTargetRow, 0, 3);
            _txtSyncTarget = new TextBox { Dock = DockStyle.Fill, Margin = new Padding(0, 3, 0, 3) };
            syncTbl.Controls.Add(_txtSyncTarget, 1, 3);
            syncTbl.SetColumnSpan(_txtSyncTarget, 2);

            var credInit = CloudAccountStore.Load();
            _lblCredRow = new Label { Dock = DockStyle.Fill, Text = "账号/凭据:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            syncTbl.Controls.Add(_lblCredRow, 0, 4);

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
            _lblOAuthState = new Label { Dock = DockStyle.Fill, Font = UiTheme.FontRegular(8.4F), ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft, Text = "未绑定账号" };
            _btnOAuthLogin = UiTheme.CreateButton("🔑 登录绑定", 0, 1, 92, 26, UiTheme.PrimarySoft, UiTheme.Primary, true);
            _btnOAuthLogin.Dock = DockStyle.Right;
            _btnOAuthLogin.Click += OnOAuthLoginClick;
            _btnOAuthUnbind = UiTheme.CreateButton("解绑", 0, 1, 52, 26, UiTheme.DangerSoft, UiTheme.Danger, false);
            _btnOAuthUnbind.Dock = DockStyle.Right;
            _btnOAuthUnbind.Click += OnOAuthUnbindClick;
            _oauthRow.Controls.Add(_lblOAuthState);
            _oauthRow.Controls.Add(_btnOAuthLogin);
            _oauthRow.Controls.Add(_btnOAuthUnbind);

            credContainer.Controls.Add(_wdSplit);
            credContainer.Controls.Add(_oauthRow);
            syncTbl.Controls.Add(credContainer, 1, 4);
            syncTbl.SetColumnSpan(credContainer, 2);

            syncTbl.Controls.Add(new Label { Dock = DockStyle.Fill, Text = "加密口令:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft }, 0, 5);
            _txtSyncPwd = new TextBox { Dock = DockStyle.Fill, UseSystemPasswordChar = true, Text = credInit.SyncPassphrase ?? "", Margin = new Padding(0, 3, 0, 3) };
            UiTheme.SetPlaceholder(_txtSyncPwd, "PBKDF2-SHA256 加密全部配置与密钥（DPAPI 本机记住）");
            syncTbl.Controls.Add(_txtSyncPwd, 1, 5);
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
            syncTbl.Controls.Add(_lblV2DirRow, 0, 6);
            syncTbl.Controls.Add(_pnlV2DirRow, 1, 6);
            syncTbl.SetColumnSpan(_pnlV2DirRow, 2);

            _chkCloseV2OnRestore = new CheckBox
            {
                Dock = DockStyle.Fill,
                Height = 24,
                Checked = true,
                Text = "还原 V2rayN 前自动关闭运行中进程（防止库锁死）"
            };
            syncTbl.Controls.Add(_chkCloseV2OnRestore, 0, 7);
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
            syncTbl.Controls.Add(syncBtnSplit, 0, 8);
            syncTbl.SetColumnSpan(syncBtnSplit, 3);

            _lblSyncStatus = new Label
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                MaximumSize = new Size(_compactMode ? 360 : 540, 0),
                Font = UiTheme.FontRegular(8.1F),
                ForeColor = UiTheme.TextSub,
                Padding = new Padding(0, 3, 0, 0),
                Text = "• 稳妥推荐：WebDAV（坚果云 / Alist / Nextcloud）或自有 S3（Altare / R2 / 甲骨文）；OAuth 建议填自建 Broker，换机输口令可还原全部配置与密钥。"
            };
            syncTbl.Controls.Add(_lblSyncStatus, 0, 9);
            syncTbl.SetColumnSpan(_lblSyncStatus, 3);

            Controls.Add(syncTbl);
            UpdateChannelFields();
            UpdateV2Visibility();
        }

        public void RefreshState()
        {
            _hubCfg = ProxyHubConfig.Load();
            SelectChannelInCombo((_hubCfg.SyncChannel ?? "s3").ToLowerInvariant());
            var cred = CloudAccountStore.Load();
            _txtWebDavPass.Text = cred.WebDavPassword ?? "";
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

        void UpdateChannelFields()
        {
            string ch = SelectedChannelKey();
            bool isOAuth = (ch == "onedrive" || ch == "gdrive" || ch == "baidu" || ch == "dropbox");
            _wdSplit.Visible = !isOAuth;
            _oauthRow.Visible = isOAuth;

            if (ch == "s3")
            {
                _lblTargetRow.Text = "S3 目录前缀:";
                _txtSyncTarget.UseSystemPasswordChar = false;
                _txtSyncTarget.Text = V2rayNSyncEngine.S3BackupPrefix;
                _txtSyncTarget.ReadOnly = true;
                _lblCredRow.Text = "WebDAV 凭据:";
                _txtWebDavUser.Enabled = false;
                _txtWebDavPass.Enabled = false;
            }
            else if (ch == "webdav")
            {
                _lblTargetRow.Text = "WebDAV 地址:";
                _txtSyncTarget.UseSystemPasswordChar = false;
                _txtSyncTarget.ReadOnly = false;
                _txtSyncTarget.Text = string.IsNullOrEmpty(_hubCfg.WebDavUrl) ? "https://dav.jianguoyun.com/dav/ContextToolbox/" : _hubCfg.WebDavUrl;
                _lblCredRow.Text = "WebDAV 凭据:";
                _txtWebDavUser.Enabled = true;
                _txtWebDavPass.Enabled = true;
            }
            else if (isOAuth)
            {
                _lblTargetRow.Text = "Auth 中转:";
                _txtSyncTarget.ReadOnly = false;
                _txtSyncTarget.UseSystemPasswordChar = true;
                _txtSyncTarget.Text = CloudAccountStore.Load().AuthBrokerUrl ?? "";
                UiTheme.SetPlaceholder(_txtSyncTarget, "填写自建 Auth Broker HTTPS 地址（截图自动掩码隐藏）");
                _lblCredRow.Text = "账号状态:";
                var prof = CloudAccountStore.GetProfile(ch);
                if (prof != null && prof.IsBound)
                {
                    _lblOAuthState.ForeColor = UiTheme.Success;
                    _lblOAuthState.Text = "✔ " + (prof.AccountLabel ?? "已绑定");
                    _btnOAuthLogin.Text = "切换账号";
                    _btnOAuthUnbind.Visible = true;
                }
                else
                {
                    _lblOAuthState.ForeColor = UiTheme.TextSub;
                    _lblOAuthState.Text = "未绑定 " + CloudAuthClient.GetProviderLabel(ch);
                    _btnOAuthLogin.Text = "🔑 登录绑定";
                    _btnOAuthUnbind.Visible = false;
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
            }
        }

        public void SaveInputs()
        {
            _hubCfg.V2rayNDir = _txtV2Dir.Text.Trim();
            string ch = SelectedChannelKey();
            _hubCfg.SyncChannel = ch;
            if (ch == "webdav")
            {
                _hubCfg.WebDavUrl = _txtSyncTarget.Text.Trim();
                _hubCfg.WebDavUser = _txtWebDavUser.Text.Trim();
                CloudAccountStore.SaveSyncCredentials(null, _txtWebDavPass.Text, _txtSyncPwd.Text);
            }
            else if (ch == "onedrive" || ch == "gdrive" || ch == "baidu" || ch == "dropbox")
            {
                CloudAccountStore.SaveSyncCredentials(_txtSyncTarget.Text.Trim(), null, _txtSyncPwd.Text);
            }
            else if (ch == "local")
            {
                _hubCfg.LocalSyncFile = _txtSyncTarget.Text.Trim();
                CloudAccountStore.SaveSyncCredentials(null, null, _txtSyncPwd.Text);
            }
            else
            {
                CloudAccountStore.SaveSyncCredentials(null, null, _txtSyncPwd.Text);
            }
            _hubCfg.Save();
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

        void OnOAuthLoginClick(object sender, EventArgs e)
        {
            SaveInputs();
            string ch = SelectedChannelKey();
            string broker = _txtSyncTarget.Text.Trim();
            if (_oauthCts != null) { try { _oauthCts.Cancel(); } catch { } }
            _oauthCts = new CancellationTokenSource();
            var ct = _oauthCts.Token;

            _btnOAuthLogin.Enabled = false;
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
                        UpdateChannelFields();
                        _lblSyncStatus.Text = "✔ 已成功绑定 " + CloudAuthClient.GetProviderLabel(ch) + "：" + prof.AccountLabel;
                    });
                }
                catch (Exception ex)
                {
                    SafeUi(() =>
                    {
                        _btnOAuthLogin.Enabled = true;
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
            CloudAccountStore.RemoveProfile(ch);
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
}
