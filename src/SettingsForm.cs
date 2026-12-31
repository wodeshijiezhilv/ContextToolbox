// SettingsForm.cs
// 统一分层设置窗口（3 页签：模块与右键开关 / Altare 云端与短链 / FFmpeg 与网络）+ 口令解锁与导出 config.enc
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace ContextToolbox
{
    internal class UnlockForm : Form
    {
        readonly string _encPath;
        readonly bool _importMode;
        TextBox _txtPass;
        Label _lblHint;
        Button _btnUnlock;
        Button _btnManual;

        public AppConfig UnlockedConfig { get; private set; }
        public bool WantsManualSetup { get; private set; }

        public UnlockForm(string encPath) : this(encPath, false) { }

        public UnlockForm(string encPath, bool importMode)
        {
            _encPath = encPath;
            _importMode = importMode;
            UiTheme.ApplyFormBase(this);
            Text = importMode ? "右键菜单工具箱 — 导入加密密钥 config.enc" : "右键菜单工具箱 — 解锁云端加密配置";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(460, 224);

            var pnlTop = new Panel { Location = new Point(0, 0), Size = new Size(460, 56), BackColor = Color.White };
            pnlTop.Paint += (s, e) => { using (var pen = new Pen(Color.FromArgb(228, 232, 236))) e.Graphics.DrawLine(pen, 0, 55, 460, 55); };
            var lblTitle = new Label
            {
                Location = new Point(18, 10),
                Size = new Size(424, 22),
                Font = UiTheme.FontBold(10.5F),
                ForeColor = UiTheme.Primary,
                Text = importMode ? "📥 导入加密密钥包 (config.enc)" : "🔐 检测到加密密钥配置 config.enc"
            };
            var lblSub = new Label
            {
                Location = new Point(18, 33),
                Size = new Size(424, 18),
                Font = UiTheme.FontRegular(8.2F),
                ForeColor = UiTheme.TextSub,
                Text = importMode ? "输入加密口令后，将完整恢复全部多云商档案（Altare / R2 / 甲骨文等）" : "输入口令后自动恢复云端密钥到本机，后续不再询问"
            };
            pnlTop.Controls.AddRange(new Control[] { lblTitle, lblSub });

            var lblPw = new Label { Location = new Point(20, 74), Size = new Size(420, 20), Text = "加密口令：" };
            _txtPass = new TextBox { Location = new Point(20, 98), Size = new Size(420, 26), UseSystemPasswordChar = true };
            _lblHint = new Label { Location = new Point(20, 130), Size = new Size(420, 22), Font = UiTheme.FontRegular(8.3F), ForeColor = UiTheme.TextSub, Text = "来源：" + FormatUtil.Ellipsis(_encPath, 56) };

            _btnManual = UiTheme.CreateButton(importMode ? "取消" : "跳过，稍后手动设置", 20, 168, importMode ? 96 : 152, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnManual.Click += (s, e) => { WantsManualSetup = !importMode; DialogResult = DialogResult.Cancel; Close(); };

            _btnUnlock = UiTheme.CreateButton(importMode ? "解密并导入" : "解锁并恢复", 320, 168, 120, 34, UiTheme.Primary, Color.White, true);
            _btnUnlock.Click += OnUnlockClick;

            Controls.AddRange(new Control[] { pnlTop, lblPw, _txtPass, _lblHint, _btnManual, _btnUnlock });
            AcceptButton = _btnUnlock;
        }

        void OnUnlockClick(object sender, EventArgs e)
        {
            string pw = _txtPass.Text;
            if (string.IsNullOrEmpty(pw)) { _lblHint.ForeColor = UiTheme.Danger; _lblHint.Text = "请输入口令。"; return; }
            _btnUnlock.Enabled = false;
            _btnManual.Enabled = false;
            _txtPass.Enabled = false;
            _lblHint.ForeColor = UiTheme.Primary;
            _lblHint.Text = "正在校验口令并解密（PBKDF2 60 万次迭代）...";

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    byte[] plain = ConfigCrypto.DecryptBytes(File.ReadAllBytes(_encPath), pw);
                    if (plain == null)
                    {
                        BeginInvoke((Action)(() =>
                        {
                            _btnUnlock.Enabled = true; _btnManual.Enabled = true; _txtPass.Enabled = true;
                            _lblHint.ForeColor = UiTheme.Danger; _lblHint.Text = "❌ 口令错误或文件已损坏。";
                        }));
                        return;
                    }
                    var cfg = AppConfig.LoadUnified();
                    if (!cfg.ImportSecretFromBytes(plain))
                        throw new Exception("解密成功但未包含有效云端密钥或云商档案");
                    cfg.SaveAll();
                    BeginInvoke((Action)(() => { UnlockedConfig = cfg; DialogResult = DialogResult.OK; Close(); }));
                }
                catch (Exception ex)
                {
                    BeginInvoke((Action)(() =>
                    {
                        _btnUnlock.Enabled = true; _btnManual.Enabled = true; _txtPass.Enabled = true;
                        _lblHint.ForeColor = UiTheme.Danger; _lblHint.Text = "解密失败：" + ex.Message;
                    }));
                }
            });
        }
    }

    internal class ExportEncDialog : Form
    {
        readonly AppConfig _cfg;
        TextBox _txtPath, _txtPw1, _txtPw2;
        Label _lblMsg;
        Button _btnOk;

        public ExportEncDialog(AppConfig cfg)
        {
            _cfg = cfg;
            UiTheme.ApplyFormBase(this);
            Text = "导出加密密钥 (config.enc)";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(490, 294);

            int profCount = 0;
            if (cfg.ProviderProfiles != null)
            {
                foreach (var p in cfg.ProviderProfiles.Values)
                    if (p != null && !string.IsNullOrEmpty(p.Bucket) && !string.IsNullOrEmpty(p.AccessKey)) profCount++;
            }
            if (profCount == 0 && cfg.HasCloudCredentials()) profCount = 1;

            var lblIntro = new Label
            {
                Location = new Point(18, 12),
                Size = new Size(454, 34),
                ForeColor = UiTheme.TextSub,
                Font = UiTheme.FontRegular(8.4F),
                Text = string.Format("将当前全部云商密钥档案（共 {0} 套）高强度加密导出，换电脑时点击「导入 config.enc」输口令即可还原。", profCount)
            };

            var lPath = new Label { Location = new Point(18, 52), Size = new Size(120, 20), Text = "保存位置：" };
            _txtPath = new TextBox { Location = new Point(18, 74), Size = new Size(376, 24), Text = AppPaths.GetTargetEncConfigPath() };
            var btnBrowse = UiTheme.CreateButton("浏览...", 400, 73, 72, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnBrowse.Click += (s, e) =>
            {
                using (var sfd = new SaveFileDialog
                {
                    Title = "选择导出加密密钥路径",
                    Filter = "加密密钥包 (*.enc)|*.enc|所有文件|*.*",
                    FileName = Path.GetFileName(_txtPath.Text),
                    InitialDirectory = Path.GetDirectoryName(_txtPath.Text) ?? ""
                })
                {
                    if (sfd.ShowDialog(this) == DialogResult.OK) _txtPath.Text = sfd.FileName;
                }
            };

            var l1 = new Label { Location = new Point(18, 108), Size = new Size(120, 20), Text = "设置口令：" };
            _txtPw1 = new TextBox { Location = new Point(18, 130), Size = new Size(454, 24), UseSystemPasswordChar = true };
            var l2 = new Label { Location = new Point(18, 162), Size = new Size(120, 20), Text = "确认口令：" };
            _txtPw2 = new TextBox { Location = new Point(18, 184), Size = new Size(454, 24), UseSystemPasswordChar = true };
            _lblMsg = new Label { Location = new Point(18, 214), Size = new Size(454, 20), Font = UiTheme.FontRegular(8.2F), ForeColor = UiTheme.TextSub, Text = "口令至少 8 位，建议 12 位以上（PBKDF2 60万次 + HMAC-SHA256）" };

            var btnCancel = UiTheme.CreateButton("取消", 272, 244, 88, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnCancel.DialogResult = DialogResult.Cancel;
            _btnOk = UiTheme.CreateButton("🔐 生成并导出", 368, 244, 104, 34, UiTheme.Primary, Color.White, true);
            _btnOk.Click += OnExportClick;

            Controls.AddRange(new Control[] { lblIntro, lPath, _txtPath, btnBrowse, l1, _txtPw1, l2, _txtPw2, _lblMsg, btnCancel, _btnOk });
            AcceptButton = _btnOk;
        }

        void OnExportClick(object sender, EventArgs e)
        {
            string target = (_txtPath.Text ?? "").Trim();
            if (string.IsNullOrEmpty(target)) { _lblMsg.ForeColor = UiTheme.Danger; _lblMsg.Text = "请填写保存路径。"; return; }
            if (_txtPw1.Text.Length < 8) { _lblMsg.ForeColor = UiTheme.Danger; _lblMsg.Text = "口令至少 8 位。"; return; }
            if (_txtPw1.Text != _txtPw2.Text) { _lblMsg.ForeColor = UiTheme.Danger; _lblMsg.Text = "两次输入不一致。"; return; }
            _btnOk.Enabled = false;
            _lblMsg.ForeColor = UiTheme.Primary;
            _lblMsg.Text = "正在高强度加密...";
            string pw = _txtPw1.Text;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    byte[] enc = ConfigCrypto.EncryptBytes(_cfg.SerializeSecretToUtf8(), pw);
                    string dir = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllBytes(target, enc);
                    BeginInvoke((Action)(() =>
                    {
                        ModernDialog.Show(this, "导出成功", "已安全写入：\n" + target, ModernDialogType.Success);
                        DialogResult = DialogResult.OK; Close();
                    }));
                }
                catch (Exception ex)
                {
                    BeginInvoke((Action)(() => { _btnOk.Enabled = true; _lblMsg.ForeColor = UiTheme.Danger; _lblMsg.Text = ex.Message; }));
                }
            });
        }
    }

    internal class SettingsForm : Form
    {
        AppConfig _editing;
        CloudSyncControl _cloudSync;

        // Tab 1: 模块与右键菜单
        CheckBox _chkModFastCopy;
        CheckBox _chkLocalFgWindow;
        CheckBox _chkModAltare;
        CheckBox _chkModUnlocker;
        CheckBox _chkModQuick;
        CheckBox _chkTopCopyPath;
        CheckBox _chkFastCopyHotkeys;
        CheckBox _chkExplorerCtrlTakeover;
        CheckBox _chkClipGuard;
        CheckBox _chkDaemonAutoCopy;

        // Tab 2: 📌 外置顶层右键菜单（紧邻「右键菜单工具箱 >」下方）
        readonly System.Collections.Generic.List<TopMenuEntry> _topMenuDraft = new System.Collections.Generic.List<TopMenuEntry>();
        DoubleBufferedListView _lvTopMenu;
        Label _lblTopMenuPreview;
        bool _suppressTopMenuCheck;
        bool _topMenuRefreshQueued;

        // Tab 3: ⌨ 快捷键设置（6 组可自定义）
        readonly System.Collections.Generic.Dictionary<string, TextBox> _hkBoxes = new System.Collections.Generic.Dictionary<string, TextBox>();
        readonly System.Collections.Generic.Dictionary<string, HotkeyBinding> _hkDraft = new System.Collections.Generic.Dictionary<string, HotkeyBinding>();

        // Tab 3: 云端对象存储（S3 兼容）与短链
        ComboBox _cboProvider;
        Label _lblProviderTip;
        TextBox _txtBucket, _txtAccessKey, _txtSecretKey, _txtEndpoint, _txtRegion;
        CheckBox _chkShowSecret, _chkPathStyle;
        NumericUpDown _numQuotaGb;
        ComboBox _cboDefaultDays, _cboShortMode;
        TextBox _txtWorkerUrl;
        CheckBox _chkWorkerRaw;
        bool _suppressProviderChange;
        string _activeProviderId;
        readonly System.Collections.Generic.Dictionary<string, CloudProviderProfile> _profileDrafts =
            new System.Collections.Generic.Dictionary<string, CloudProviderProfile>(StringComparer.OrdinalIgnoreCase);

        // Tab 3: FFmpeg 与网络
        TextBox _txtFfmpegPath;
        Label _lblFfmpegState;
        CheckBox _chkFfmpegDefault;
        ComboBox _cboFfmpegPreset;
        CheckBox _chkBypassProxy;
        ComboBox _cboParallel;
        CheckBox _chkAutoUpdate;

        // Tab 4: 🎵 听歌识曲（网易云 + Shazam）
        CheckBox _chkMusicRecEnable;
        ComboBox _cboMusicRecEngines;
        ComboBox _cboMusicRecSource;
        NumericUpDown _numMusicRecSilence;
        NumericUpDown _numMusicRecMaxSec;
        CheckBox _chkMusicRecShazamProxy;
        CheckBox _chkMusicRecNcmProxy;
        CheckBox _chkMusicRecSaveHistory;

        TabControl _tabs;
        TextBox _txtSearch;
        ListBox _lstSearchResults;
        Label _lblFooterMsg;
        Button _btnTest, _btnImportEnc, _btnExportEnc, _btnSave;

        class SettingSearchEntry
        {
            public string Title;
            public string Keywords;
            public int TabIndex;
            public Control Target;
            public override string ToString() { return Title; }
        }
        readonly System.Collections.Generic.List<SettingSearchEntry> _searchIndex = new System.Collections.Generic.List<SettingSearchEntry>();

        readonly int _initialTab;
        readonly bool _focusSearchOnOpen;
        readonly string _initialSearchQuery;
        public AppConfig SavedConfig { get; private set; }

        public SettingsForm(AppConfig existing) : this(existing, 0, false, null) { }

        public SettingsForm(AppConfig existing, int initialTab) : this(existing, initialTab, false, null) { }

        public SettingsForm(AppConfig existing, int initialTab, bool focusSearch) : this(existing, initialTab, focusSearch, null) { }

        public SettingsForm(AppConfig existing, int initialTab, bool focusSearch, string initialSearchQuery)
        {
            _editing = existing != null ? existing.Clone() : AppConfig.LoadUnified();
            _initialTab = initialTab;
            _focusSearchOnOpen = focusSearch;
            _initialSearchQuery = (initialSearchQuery ?? "").Trim();
            InitProfileDrafts();
            InitHotkeyDraft();
            InitTopMenuDraft();
            InitializeUi();
            UpdateFfmpegHint();
            UpdateWorkerFields();
            UpdateTopMenuPreview();
            BuildSearchIndex();
            if (_focusSearchOnOpen || !string.IsNullOrEmpty(_initialSearchQuery))
            {
                Shown += (s, e) =>
                {
                    if (_txtSearch == null) return;
                    _txtSearch.Focus();
                    if (!string.IsNullOrEmpty(_initialSearchQuery))
                    {
                        _txtSearch.Text = _initialSearchQuery;
                        _txtSearch.SelectionStart = _txtSearch.Text.Length;
                        if (_lstSearchResults != null && _lstSearchResults.Items.Count == 1)
                            ActivateSelectedSearchResult();
                    }
                };
            }
        }

        void InitProfileDrafts()
        {
            _profileDrafts.Clear();
            if (_editing.ProviderProfiles != null)
            {
                foreach (var kv in _editing.ProviderProfiles)
                    if (kv.Value != null) _profileDrafts[kv.Key] = kv.Value.Clone();
            }
            _activeProviderId = (_editing.CloudProvider ?? "altare").ToLowerInvariant();
            if (!_profileDrafts.ContainsKey(_activeProviderId))
                _profileDrafts[_activeProviderId] = _editing.SnapshotCurrentProfile();
        }

        void InitTopMenuDraft()
        {
            _topMenuDraft.Clear();
            if (_editing.Settings.TopMenuItems != null)
            {
                foreach (var e in _editing.Settings.TopMenuItems)
                    if (e != null) _topMenuDraft.Add(e.Clone());
            }
        }

        void InitHotkeyDraft()
        {
            var s = _editing.Settings;
            _hkDraft["open_center"] = s.HkOpenCenter != null ? s.HkOpenCenter.Clone() : HotkeyBinding.Make(0, 121);
            _hkDraft["copy"]   = s.HkCopy != null ? s.HkCopy.Clone() : HotkeyBinding.Make(1, (uint)'C');
            _hkDraft["cut"]    = s.HkCut != null ? s.HkCut.Clone() : HotkeyBinding.Make(1, (uint)'X');
            _hkDraft["paste"]  = s.HkPaste != null ? s.HkPaste.Clone() : HotkeyBinding.Make(1, (uint)'V');
            _hkDraft["undo"]   = s.HkUndo != null ? s.HkUndo.Clone() : HotkeyBinding.Make(0, 0);
            _hkDraft["unlock"] = s.HkUnlock != null ? s.HkUnlock.Clone() : HotkeyBinding.Make(1, (uint)'U');
            _hkDraft["shred"]  = s.HkShred != null ? s.HkShred.Clone() : HotkeyBinding.Make(5, (uint)'D');
            _hkDraft["music_rec"] = s.HkMusicRec != null ? s.HkMusicRec.Clone() : HotkeyBinding.Make(1, (uint)'M');
        }

        void InitializeUi()
        {
            UiTheme.ApplyFormBase(this);
            Text = "右键菜单工具箱 — 统一设置（可缩放 · 支持搜索直达）";
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(740, 560);
            ClientSize = new Size(780, 620);

            // 顶部即时搜索栏（支持关键词直达任意设置项）
            var searchBar = new Panel
            {
                Location = new Point(12, 10),
                Size = new Size(756, 36),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = UiTheme.CardBg
            };
            searchBar.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, searchBar.ClientRectangle, UiTheme.CardBorder, 6);
            searchBar.Resize += (s, e) => searchBar.Invalidate();

            var lblSearch = new Label
            {
                Location = new Point(10, 7),
                Size = new Size(84, 22),
                Font = UiTheme.FontBold(8.8F),
                ForeColor = UiTheme.Primary,
                TextAlign = ContentAlignment.MiddleLeft,
                Text = "🔍 搜索设置:"
            };
            _txtSearch = new TextBox
            {
                Location = new Point(98, 6),
                Size = new Size(586, 24),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            UiTheme.SetPlaceholder(_txtSearch, "输入关键词直达设置，如：WebDAV / InfiniCLOUD / F10 / config.enc / Ctrl+V / FFmpeg / 自动更新 / 代理");
            _txtSearch.TextChanged += OnSearchTextChanged;
            _txtSearch.KeyDown += OnSearchKeyDown;

            var btnClearSearch = UiTheme.CreateButton("清除", 690, 5, 56, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnClearSearch.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnClearSearch.Click += (s, e) => { _txtSearch.Text = ""; _lstSearchResults.Visible = false; };

            searchBar.Controls.AddRange(new Control[] { lblSearch, _txtSearch, btnClearSearch });

            _tabs = new TabControl
            {
                Location = new Point(12, 54),
                Size = new Size(756, 484),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(9.2F)
            };

            var tabSize = new Size(748, 456);
            var tabModules     = new TabPage(" 🧩 模块开关 ") { BackColor = UiTheme.Bg, Padding = new Padding(8), Size = tabSize, AutoScroll = true, AutoScrollMargin = new Size(0, 12) };
            var tabTopMenu     = new TabPage(" 📌 外置右键 ") { BackColor = UiTheme.Bg, Padding = new Padding(8), Size = tabSize, AutoScroll = true, AutoScrollMargin = new Size(0, 12) };
            var tabHotkeys     = new TabPage(" ⌨ 快捷键 ") { BackColor = UiTheme.Bg, Padding = new Padding(8), Size = tabSize, AutoScroll = true, AutoScrollMargin = new Size(0, 12) };
            var tabCloud       = new TabPage(" ☁ 云分享 (S3) ") { BackColor = UiTheme.Bg, Padding = new Padding(8), Size = tabSize, AutoScroll = true, AutoScrollMargin = new Size(0, 12) };
            var tabFfNet       = new TabPage(" 🎬 媒体/识曲/网络 ") { BackColor = UiTheme.Bg, Padding = new Padding(8), Size = tabSize, AutoScroll = true, AutoScrollMargin = new Size(0, 12) };
            var tabAccountSync = new TabPage(" 🔑 配置同步与账号 ") { BackColor = UiTheme.Bg, Padding = new Padding(8), Size = tabSize, AutoScroll = true, AutoScrollMargin = new Size(0, 12) };

            _lblFooterMsg = new Label
            {
                Location = new Point(14, 546),
                Size = new Size(752, 20),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.3F),
                ForeColor = UiTheme.TextSub,
                Text = "保存设置后将自动同步更新右键菜单，并热通知后台单托盘守护立即生效。"
            };

            _btnTest = UiTheme.CreateButton("🔗 测试连接", 12, 574, 134, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnTest.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnTest.Click += OnTestCloudClick;

            var btnCancel = UiTheme.CreateButton("取消", 562, 574, 88, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnCancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            btnCancel.DialogResult = DialogResult.Cancel;

            _btnSave = UiTheme.CreateButton("💾 保存并应用", 658, 574, 110, 34, UiTheme.Primary, Color.White, true);
            _btnSave.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            _btnSave.Click += OnSaveClick;

            _lstSearchResults = new ListBox
            {
                Location = new Point(110, 44),
                Size = new Size(586, 184),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(9.0F),
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.White,
                Visible = false,
                IntegralHeight = false
            };
            _lstSearchResults.Click += (s, e) => ActivateSelectedSearchResult();
            _lstSearchResults.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { ActivateSelectedSearchResult(); e.SuppressKeyPress = true; }
                else if (e.KeyCode == Keys.Escape) { _lstSearchResults.Visible = false; _txtSearch.Focus(); e.SuppressKeyPress = true; }
            };

            // 先挂载 TabPages 与 Controls 再构建页签内部控件，确保 Anchor 与滚动区正确
            _tabs.TabPages.AddRange(new[] { tabModules, tabTopMenu, tabHotkeys, tabCloud, tabFfNet, tabAccountSync });
            Controls.AddRange(new Control[] { searchBar, _tabs, _lblFooterMsg, _btnTest, btnCancel, _btnSave, _lstSearchResults });
            _lstSearchResults.BringToFront();

            BuildModulesTab(tabModules);
            BuildTopMenuTab(tabTopMenu);
            BuildHotkeysTab(tabHotkeys);
            BuildCloudTab(tabCloud);
            BuildFfmpegNetTab(tabFfNet);
            BuildAccountSyncTab(tabAccountSync);

            if (_initialTab >= 0 && _initialTab < _tabs.TabPages.Count) _tabs.SelectedIndex = _initialTab;
            _tabs.SelectedIndexChanged += (s, e) => UpdateFooterTestButton();
            UpdateFooterTestButton();
        }

        void UpdateFooterTestButton()
        {
            if (_btnTest == null || _tabs == null) return;
            // Tab 5「配置同步与账号」渠道旁已有内联「🔗 测试」按钮，底栏仅在 Tab 3「云分享(S3)」显示测试按钮，杜绝重复
            if (_tabs.SelectedIndex == 3)
            {
                _btnTest.Visible = true;
                _btnTest.Text = "🔗 测试 S3 连接";
            }
            else
            {
                _btnTest.Visible = false;
            }
        }

        void RegisterSearch(string title, string keywords, int tabIndex, Control target)
        {
            if (target == null) return;
            _searchIndex.Add(new SettingSearchEntry { Title = title, Keywords = (title + " " + keywords).ToLowerInvariant(), TabIndex = tabIndex, Target = target });
        }

        void BuildSearchIndex()
        {
            _searchIndex.Clear();
            RegisterSearch("🧩 FastCopy 本地极速复制 / 移动开关", "fastcopy 复制 移动 撤销 模块", 0, _chkModFastCopy);
            RegisterSearch("🧩 本地复制/移动弹出独立前台进度窗", "进度窗 前台 静默 localusefgwindow", 0, _chkLocalFgWindow);
            RegisterSearch("🧩 云端对象存储分享模块开关 (S3)", "altare s3 云端 分享 视频 模块", 0, _chkModAltare);
            RegisterSearch("🧩 文件占用解锁模块开关 (Unlocker)", "unlocker 解锁 占用 粉碎", 0, _chkModUnlocker);
            RegisterSearch("🧩 快捷工具与批量整理模块开关", "快捷 复制路径 哈希 解散 归档 混淆 打包", 0, _chkModQuick);
            RegisterSearch("🧩 ClipGuard 剪贴板监控与网易 UU 自动断环", "clipguard 剪贴板 uu 断环 守护", 0, _chkClipGuard);
            RegisterSearch("🧩 云端上传完成后自动复制分享链接", "自动复制 链接 剪贴板", 0, _chkDaemonAutoCopy);

            RegisterSearch("📌 自定义外置顶层右键菜单（顺序与文案）", "右键 外置 顶层 菜单 顺序 改名 置顶", 1, _lvTopMenu);

            RegisterSearch("⌨ 启用 FastCopy 全局快捷键总开关", "热键 快捷键 总开关 fastcopy", 2, _chkFastCopyHotkeys);
            if (_hkBoxes.ContainsKey("open_center")) RegisterSearch("⌨ 一键打开工具箱控制中心快捷键 (F10)", "f10 f9 快捷键 热键 唤起 呼出 控制中心", 2, _hkBoxes["open_center"]);
            if (_hkBoxes.ContainsKey("copy")) RegisterSearch("⌨ 极速复制热键 (Alt+C)", "alt+c 快捷键 热键 复制 copy", 2, _hkBoxes["copy"]);
            if (_hkBoxes.ContainsKey("cut")) RegisterSearch("⌨ 极速剪切热键 (Alt+X)", "alt+x 快捷键 热键 剪切 移动 cut", 2, _hkBoxes["cut"]);
            if (_hkBoxes.ContainsKey("paste")) RegisterSearch("⌨ 极速粘贴热键 (Alt+V)", "alt+v 快捷键 热键 粘贴 paste", 2, _hkBoxes["paste"]);
            if (_hkBoxes.ContainsKey("undo")) RegisterSearch("⌨ 撤销上次复制/移动热键", "undo 撤销 热键 快捷键", 2, _hkBoxes["undo"]);
            if (_hkBoxes.ContainsKey("unlock")) RegisterSearch("⌨ 一键解除占用热键 (Alt+U)", "alt+u 解锁 占用 热键 unlock", 2, _hkBoxes["unlock"]);
            if (_hkBoxes.ContainsKey("shred")) RegisterSearch("⌨ 一键解锁并粉碎热键 (Alt+Shift+D)", "alt+shift+d 粉碎 删除 解锁 热键 shred", 2, _hkBoxes["shred"]);
            if (_hkBoxes.ContainsKey("music_rec")) RegisterSearch("⌨ 听歌识曲全局热键 (Alt+M)", "alt+m 听歌识曲 网易云 shazam 热键 快捷键", 2, _hkBoxes["music_rec"]);
            RegisterSearch("⌨ 智能接管资源管理器原生 Ctrl+C/X/V/Z/Y", "ctrl+c ctrl+x ctrl+v ctrl+z ctrl+y 接管 资源管理器 钩子", 2, _chkExplorerCtrlTakeover);

            RegisterSearch("☁ 云分享 S3 服务商预设（Altare / 甲骨文 / R2 / AWS / MinIO）", "s3 altare r2 cloudflare oracle 甲骨文 minio 分享 服务商", 3, _cboProvider);
            RegisterSearch("☁ S3 存储桶名称 (Bucket)", "bucket 桶名 s3 凭证", 3, _txtBucket);
            RegisterSearch("☁ S3 Access Key ID", "access key ak s3 密钥 凭证", 3, _txtAccessKey);
            RegisterSearch("☁ S3 Secret Access Key", "secret key sk s3 密钥 凭证 密码", 3, _txtSecretKey);
            RegisterSearch("☁ S3 接口地址 (Endpoint)", "endpoint 接口 域名 地址 s3", 3, _txtEndpoint);
            RegisterSearch("☁ S3 区域 (Region) 与 Path-Style 寻址风格", "region 区域 path-style virtual-hosted 寻址", 3, _txtRegion);
            RegisterSearch("☁ S3 空间配额上限 (GB)", "配额 quota 容量 上限 gb 10gb 20gb", 3, _numQuotaGb);
            RegisterSearch("☁ S3 上传默认保留天数 / 永久保留", "保留 天数 过期 永久 keep defaultdays", 3, _cboDefaultDays);
            RegisterSearch("☁ 分享链接样式（预签名 / Worker 短链 / 第三方短链）", "短链 预签名 链接 样式 微信", 3, _cboShortMode);
            RegisterSearch("☁ Cloudflare Worker 短链自定义域名", "worker 域名 短链 raw cloudflare", 3, _txtWorkerUrl);

            RegisterSearch("🎬 FFmpeg 可执行文件路径", "ffmpeg 路径 视频 压缩 exe", 4, _txtFfmpegPath);
            RegisterSearch("🎬 默认启用 FFmpeg 视频压缩开关", "ffmpeg 默认 压缩 视频", 4, _chkFfmpegDefault);
            RegisterSearch("🎬 FFmpeg 视频压缩默认预设 (H.264 / 1080p)", "ffmpeg 预设 preset h264 1080p 720p 画质 码率", 4, _cboFfmpegPreset);
            RegisterSearch("🌐 S3 强制直连绕过系统代理", "代理 proxy 直连 绕过 系统代理", 4, _chkBypassProxy);
            RegisterSearch("🌐 S3 分片并发上传线程数", "线程 并发 限速 上传速度 parallel", 4, _cboParallel);
            RegisterSearch("🔄 GitHub 软件版本与每日自动检查更新", "更新 版本 github 自动更新 升级 check update", 4, _chkAutoUpdate);
            RegisterSearch("🎵 听歌识曲模块开关与音源策略（网易云 + Shazam）", "听歌识曲 识曲 网易云 shazam 声卡 麦克风 内录 bgm music", 4, _chkMusicRecEnable);
            RegisterSearch("🎵 听歌识曲引擎策略与代理分流", "听歌识曲 引擎 并发 代理 shazam 网易云", 4, _cboMusicRecEngines);

            if (_cloudSync != null)
            {
                RegisterSearch("🔑 配置云同步渠道选择（WebDAV / Google Drive / OneDrive / S3）", "同步 渠道 onedrive googledrive google 百度 dropbox s3 webdav 备份", 5, _cloudSync.SyncChannelControl);
                RegisterSearch("🔑 多 WebDAV 服务商档案切换（InfiniCLOUD / 坚果云 / Alist / Nextcloud）", "webdav infinicloud 坚果云 alist nextcloud nas 预设 档案", 5, _cloudSync.WebDavPresetControl);
                RegisterSearch("🔑 WebDAV 地址 / 自建 Auth Broker 中转地址", "webdav 地址 url auth broker 中转 域名", 5, _cloudSync.SyncTargetControl);
                RegisterSearch("🔑 WebDAV 登录账号（用户名 / 邮箱）", "webdav 账号 用户名 邮箱 user", 5, _cloudSync.WebDavUserControl);
                RegisterSearch("🔑 WebDAV 应用密码 / 授权码", "webdav 密码 授权码 应用密码 password", 5, _cloudSync.WebDavPassControl);
                RegisterSearch("🔑 端到端加密同步口令 (PBKDF2-SHA256)", "同步 口令 加密 密码 passphrase pbkdf2", 5, _cloudSync.SyncPassphraseControl);
                RegisterSearch("🔑 免域名直连 OAuth 授权向导（Google / OneDrive / Dropbox）", "oauth 直连 免域名 pkce client_id 授权 登录 绑定", 5, _cloudSync.OAuthDirectButton);
                RegisterSearch("🔑 V2rayN 目录路径（顺带加密同步配置）", "v2rayn 目录 代理 同步 路径", 5, _cloudSync.V2rayNDirControl);
                RegisterSearch("🔑 立即加密备份 / 还原云端配置快照", "加密备份 还原 备份列表 快照 换机", 5, _cloudSync.SyncPushButton);
            }
            RegisterSearch("🔐 导入 / 导出 S3 离线加密密钥包 (config.enc)", "config.enc 导入 导出 离线 密钥包 换机", 5, _btnImportEnc);
        }

        void OnSearchTextChanged(object sender, EventArgs e)
        {
            string q = (_txtSearch.Text ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(q))
            {
                _lstSearchResults.Visible = false;
                return;
            }
            string[] tokens = q.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            _lstSearchResults.BeginUpdate();
            _lstSearchResults.Items.Clear();
            foreach (var item in _searchIndex)
            {
                bool match = true;
                foreach (string tk in tokens)
                    if (!item.Keywords.Contains(tk)) { match = false; break; }
                if (match) _lstSearchResults.Items.Add(item);
            }
            _lstSearchResults.EndUpdate();
            if (_lstSearchResults.Items.Count > 0)
            {
                _lstSearchResults.SelectedIndex = 0;
                _lstSearchResults.Height = Math.Min(210, _lstSearchResults.Items.Count * 24 + 8);
                _lstSearchResults.Visible = true;
                _lstSearchResults.BringToFront();
            }
            else
            {
                _lstSearchResults.Visible = false;
            }
        }

        void OnSearchKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Down && _lstSearchResults.Visible && _lstSearchResults.Items.Count > 0)
            {
                _lstSearchResults.Focus();
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Enter && _lstSearchResults.Visible && _lstSearchResults.Items.Count > 0)
            {
                ActivateSelectedSearchResult();
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Escape)
            {
                _lstSearchResults.Visible = false;
                e.SuppressKeyPress = true;
            }
        }

        void ActivateSelectedSearchResult()
        {
            var entry = _lstSearchResults.SelectedItem as SettingSearchEntry;
            _lstSearchResults.Visible = false;
            if (entry == null) return;
            if (entry.TabIndex >= 0 && entry.TabIndex < _tabs.TabPages.Count)
                _tabs.SelectedIndex = entry.TabIndex;

            var page = _tabs.SelectedTab;
            if (entry.Target != null && !entry.Target.IsDisposed)
            {
                Control highlightTarget = entry.Target;
                if (!highlightTarget.Visible && entry.TabIndex == 5 && _cloudSync != null)
                    highlightTarget = _cloudSync.SyncChannelControl ?? (Control)_cloudSync;
                try { if (page != null && highlightTarget != null) page.ScrollControlIntoView(highlightTarget); } catch { }
                try { if (highlightTarget != null && highlightTarget.CanFocus) highlightTarget.Focus(); } catch { }
                FlashHighlightControl(highlightTarget);
            }
            _lblFooterMsg.ForeColor = UiTheme.Primary;
            _lblFooterMsg.Text = "🔍 已定位到：" + entry.Title;
        }

        void FlashHighlightControl(Control ctl)
        {
            if (ctl == null || ctl.IsDisposed) return;
            Color origBg = ctl.BackColor;
            try { ctl.BackColor = UiTheme.WarningSoft; } catch { return; }
            var t = new System.Windows.Forms.Timer { Interval = 1100 };
            t.Tick += (s, e) =>
            {
                t.Stop();
                t.Dispose();
                if (!ctl.IsDisposed) { try { ctl.BackColor = origBg; } catch { } }
            };
            t.Start();
        }

        void BuildModulesTab(TabPage tab)
        {
            var card1 = new Panel { Location = new Point(8, 8), Size = new Size(714, 236), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, BackColor = UiTheme.CardBg };
            card1.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card1.ClientRectangle, UiTheme.CardBorder, 6);
            card1.Resize += (s, e) => card1.Invalidate();

            var lblH1 = new Label { Location = new Point(14, 10), Size = new Size(680, 22), Font = UiTheme.FontBold(9.8F), ForeColor = UiTheme.Primary, Text = "右键级联菜单模块开关（保存时自动刷新 HKCU 右键菜单）" };
            _chkModFastCopy   = new CheckBox { Location = new Point(16, 38), Size = new Size(680, 24), Text = "⚡ 本地极速复制 / 移动（FastCopy 多线程引擎 + 历史撤销）", Checked = _editing.Settings.EnableFastCopy };
            _chkLocalFgWindow = new CheckBox { Location = new Point(36, 64), Size = new Size(660, 22), ForeColor = UiTheme.Teal, Text = "复制 / 移动时弹出独立紧凑进度窗（类似原版 FastCopy；取消则直接后台静默排队）", Checked = _editing.LocalUseFgWindow };
            _chkModAltare     = new CheckBox { Location = new Point(16, 90), Size = new Size(680, 24), Text = "☁ 云端对象存储分享（支持 Altare / 甲骨文云 / R2 / 通用 S3 + FFmpeg 压缩）", Checked = _editing.Settings.EnableAltare };
            _chkModUnlocker   = new CheckBox { Location = new Point(16, 116), Size = new Size(680, 24), Text = "🔓 文件占用检测与解锁（Unlocker · Restart Manager 零驱动）", Checked = _editing.Settings.EnableUnlocker };
            _chkModQuick      = new CheckBox { Location = new Point(16, 142), Size = new Size(680, 24), Text = "📋 实用快捷与整理（路径 / 哈希 / 解散文件夹 / 归档整理 / 筛最新 / 目录清单 / AI打包 / 图片混淆）", Checked = _editing.Settings.EnableQuickTools };
            _chkTopCopyPath   = new CheckBox { Location = new Point(16, 168), Size = new Size(680, 24), ForeColor = UiTheme.Primary, Text = "📌 顶层右键紧邻「右键菜单工具箱」单独显示「复制路径」（更多外置项见「📌 外置右键」页）", Checked = _editing.EnableTopCopyPath };
            _chkTopCopyPath.CheckedChanged += (s, e) => SyncTopCopyPathFromModuleTab();
            var lblNote1      = new Label { Location = new Point(16, 198), Size = new Size(680, 20), Font = UiTheme.FontRegular(8.1F), ForeColor = UiTheme.TextSub, Text = "未启用的模块会自动从右键菜单和控制中心隐藏；普通偏好与云端密钥分层隔离保存。" };
            card1.Controls.AddRange(new Control[] { lblH1, _chkModFastCopy, _chkLocalFgWindow, _chkModAltare, _chkModUnlocker, _chkModQuick, _chkTopCopyPath, lblNote1 });

            var card2 = new Panel { Location = new Point(8, 252), Size = new Size(714, 142), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, BackColor = UiTheme.CardBg };
            card2.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card2.ClientRectangle, UiTheme.CardBorder, 6);
            card2.Resize += (s, e) => card2.Invalidate();

            var lblH2 = new Label { Location = new Point(14, 10), Size = new Size(520, 22), Font = UiTheme.FontBold(9.8F), ForeColor = UiTheme.Teal, Text = "单托盘守护、剪贴板自动断环与旧版清理" };
            var btnCleanLegacy = UiTheme.CreateButton("🧹 卸载旧版 FastCopy", 548, 7, 152, 26, UiTheme.WarningSoft, UiTheme.Warning, true);
            btnCleanLegacy.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnCleanLegacy.Click += (s, e) =>
            {
                if (!LegacyFastCopyCleaner.IsInstalled())
                {
                    ModernDialog.Show(this, "未检测到旧版 FastCopy", "本机未发现旧版 FastCopyLite 残留。", ModernDialogType.Info);
                    return;
                }
                if (MessageBox.Show("确定停止旧版 FastCopyHotkey 并清理其旧右键菜单与自启项吗？（保留撤销历史）",
                    "卸载旧版 FastCopyLite", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                string msg = LegacyFastCopyCleaner.UninstallLegacy(true);
                ModernDialog.Show(this, "卸载完成", msg, ModernDialogType.Success);
            };
            _chkClipGuard       = new CheckBox { Location = new Point(16, 38), Size = new Size(560, 24), Font = UiTheme.FontBold(8.8F), ForeColor = UiTheme.Success, Text = "🛡 启用 ClipGuard 剪贴板异常监控 + 网易 UU 远程回环自动断环（日志见 logs\\clipguard.log）", Checked = _editing.Settings.EnableClipGuard };
            _chkFastCopyHotkeys = new CheckBox { Location = new Point(16, 66), Size = new Size(560, 24), Text = "启用资源管理器全局快捷键（复制 / 剪切 / 粘贴 / 一键解除占用 / 解锁粉碎）", Checked = _editing.Settings.EnableFastCopyHotkeys };
            _chkDaemonAutoCopy  = new CheckBox { Location = new Point(16, 94), Size = new Size(560, 24), Text = "云端后台队列上传完成后，自动复制分享链接到剪贴板", Checked = _editing.DaemonAutoCopy };
            card2.Controls.AddRange(new Control[] { lblH2, btnCleanLegacy, _chkClipGuard, _chkFastCopyHotkeys, _chkDaemonAutoCopy });

            tab.Controls.AddRange(new Control[] { card1, card2 });
        }

        void SyncTopCopyPathFromModuleTab()
        {
            if (_suppressTopMenuCheck) return;
            foreach (var e in _topMenuDraft)
            {
                if (string.Equals(e.Id, "copypath", StringComparison.OrdinalIgnoreCase))
                {
                    e.Enabled = _chkTopCopyPath.Checked;
                    break;
                }
            }
            RefreshTopMenuList();
        }

        void BuildTopMenuTab(TabPage tab)
        {
            var card = new Panel { Location = new Point(8, 8), Size = new Size(714, 412), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, BackColor = UiTheme.CardBg };
            card.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card.ClientRectangle, UiTheme.CardBorder, 6);
            card.Resize += (s, e) => card.Invalidate();

            var lblH = new Label
            {
                Location = new Point(14, 10),
                Size = new Size(684, 22),
                Font = UiTheme.FontBold(9.6F),
                ForeColor = UiTheme.Primary,
                Text = "📌 自定义外置顶层右键菜单（勾选的功能将紧邻排在「右键菜单工具箱 >」正下方）"
            };

            _lvTopMenu = new DoubleBufferedListView
            {
                Location = new Point(14, 38),
                Size = new Size(578, 256),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                View = View.Details,
                CheckBoxes = true,
                FullRowSelect = true,
                GridLines = true,
                HideSelection = false,
                MultiSelect = false,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            _lvTopMenu.Columns.Add("顺序", 56, HorizontalAlignment.Center);
            _lvTopMenu.Columns.Add("内置功能", 180, HorizontalAlignment.Left);
            _lvTopMenu.Columns.Add("外置显示文案", 180, HorizontalAlignment.Left);
            _lvTopMenu.Columns.Add("适用位置", 136, HorizontalAlignment.Left);
            _lvTopMenu.ItemChecked += OnTopMenuItemChecked;
            _lvTopMenu.DoubleClick += (s, e) => OnRenameTopMenuClick();

            var btnUp = UiTheme.CreateButton("▲ 上移", 602, 38, 98, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnUp.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnUp.Click += (s, e) => MoveTopMenuItem(-1);

            var btnDown = UiTheme.CreateButton("▼ 下移", 602, 74, 98, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnDown.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnDown.Click += (s, e) => MoveTopMenuItem(1);

            var btnRename = UiTheme.CreateButton("✏ 改显示名", 602, 118, 98, 30, UiTheme.PrimarySoft, UiTheme.Primary, true);
            btnRename.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRename.Click += (s, e) => OnRenameTopMenuClick();

            var btnReset = UiTheme.CreateButton("↺ 恢复默认", 602, 264, 98, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnReset.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnReset.Click += (s, e) =>
            {
                _topMenuDraft.Clear();
                foreach (var def in TopMenuCatalog.All)
                    _topMenuDraft.Add(new TopMenuEntry { Id = def.Id, Enabled = (def.Id == "copypath") });
                RefreshTopMenuList();
            };

            var lblPrevTitle = new Label
            {
                Location = new Point(14, 304),
                Size = new Size(220, 18),
                Font = UiTheme.FontBold(8.4F),
                ForeColor = UiTheme.TextSub,
                Text = "右键菜单效果预览（紧邻排列）："
            };
            _lblTopMenuPreview = new Label
            {
                Location = new Point(14, 326),
                Size = new Size(686, 72),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = Color.FromArgb(248, 250, 252),
                BorderStyle = BorderStyle.FixedSingle,
                Padding = new Padding(8, 6, 8, 6),
                Font = new Font("Microsoft YaHei UI", 8.5F),
                ForeColor = UiTheme.TextMain
            };

            card.Controls.AddRange(new Control[]
            {
                lblH, _lvTopMenu, btnUp, btnDown, btnRename, btnReset, lblPrevTitle, _lblTopMenuPreview
            });
            tab.Controls.Add(card);
            RefreshTopMenuList();
        }

        void RefreshTopMenuList()
        {
            if (_lvTopMenu == null) return;
            string selId = _lvTopMenu.SelectedItems.Count > 0 ? (_lvTopMenu.SelectedItems[0].Tag as string) : null;

            var rows = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<TopMenuEntry, TopMenuActionDef>>();
            foreach (var e in _topMenuDraft)
            {
                var def = TopMenuCatalog.Find(e.Id);
                if (def != null) rows.Add(new System.Collections.Generic.KeyValuePair<TopMenuEntry, TopMenuActionDef>(e, def));
            }

            _suppressTopMenuCheck = true;
            _lvTopMenu.BeginUpdate();
            try
            {
                bool inPlace = (_lvTopMenu.Items.Count == rows.Count);
                if (!inPlace) _lvTopMenu.Items.Clear();

                int seq = 0;
                for (int i = 0; i < rows.Count; i++)
                {
                    var e = rows[i].Key;
                    var def = rows[i].Value;
                    string label = !string.IsNullOrEmpty(e.CustomLabel) ? e.CustomLabel.Trim() : def.DefaultLabel;
                    string seqText = e.Enabled ? ("#" + (++seq)) : "-";
                    string scopeText = def.ScopeText();
                    Color fg = e.Enabled ? UiTheme.TextMain : UiTheme.TextSub;
                    bool shouldSelect = (selId != null && string.Equals(selId, e.Id, StringComparison.OrdinalIgnoreCase));

                    if (inPlace)
                    {
                        var lvi = _lvTopMenu.Items[i];
                        lvi.Tag = e.Id;
                        if (lvi.Text != seqText) lvi.Text = seqText;
                        if (lvi.Checked != e.Enabled) lvi.Checked = e.Enabled;
                        if (lvi.SubItems[1].Text != def.DefaultLabel) lvi.SubItems[1].Text = def.DefaultLabel;
                        if (lvi.SubItems[2].Text != label) lvi.SubItems[2].Text = label;
                        if (lvi.SubItems[3].Text != scopeText) lvi.SubItems[3].Text = scopeText;
                        if (lvi.ForeColor != fg) lvi.ForeColor = fg;
                        if (lvi.Selected != shouldSelect) lvi.Selected = shouldSelect;
                    }
                    else
                    {
                        var lvi = new ListViewItem(seqText) { Tag = e.Id, Checked = e.Enabled, ForeColor = fg };
                        lvi.SubItems.Add(def.DefaultLabel);
                        lvi.SubItems.Add(label);
                        lvi.SubItems.Add(scopeText);
                        if (shouldSelect) lvi.Selected = true;
                        _lvTopMenu.Items.Add(lvi);
                    }
                }
            }
            finally
            {
                _lvTopMenu.EndUpdate();
                _suppressTopMenuCheck = false;
            }
            UpdateTopMenuPreview();
        }

        void OnTopMenuItemChecked(object sender, ItemCheckedEventArgs e)
        {
            if (_suppressTopMenuCheck) return;
            string id = e.Item != null ? (e.Item.Tag as string) : null;
            if (string.IsNullOrEmpty(id)) return;
            foreach (var entry in _topMenuDraft)
            {
                if (string.Equals(entry.Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    entry.Enabled = e.Item.Checked;
                    if (string.Equals(id, "copypath", StringComparison.OrdinalIgnoreCase) && _chkTopCopyPath != null)
                    {
                        _suppressTopMenuCheck = true;
                        _chkTopCopyPath.Checked = entry.Enabled;
                        _suppressTopMenuCheck = false;
                    }
                    break;
                }
            }
            UpdateTopMenuPreview();

            // 严禁在 ListView.ItemChecked 回调中同步重建/Clear Items（WinForms 会读取失效的 stateImageIndex 15 抛 ArgumentOutOfRangeException）
            if (!_topMenuRefreshQueued && IsHandleCreated)
            {
                _topMenuRefreshQueued = true;
                BeginInvoke((Action)(() =>
                {
                    _topMenuRefreshQueued = false;
                    if (!IsDisposed) RefreshTopMenuList();
                }));
            }
        }

        void MoveTopMenuItem(int delta)
        {
            if (_lvTopMenu.SelectedItems.Count == 0) return;
            string id = _lvTopMenu.SelectedItems[0].Tag as string;
            if (string.IsNullOrEmpty(id)) return;

            int idx = -1;
            for (int i = 0; i < _topMenuDraft.Count; i++)
            {
                if (string.Equals(_topMenuDraft[i].Id, id, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
            }
            if (idx < 0) return;

            int next = idx + delta;
            if (next < 0 || next >= _topMenuDraft.Count) return;
            var item = _topMenuDraft[idx];
            _topMenuDraft.RemoveAt(idx);
            _topMenuDraft.Insert(next, item);
            RefreshTopMenuList();

            for (int i = 0; i < _lvTopMenu.Items.Count; i++)
            {
                if (string.Equals(_lvTopMenu.Items[i].Tag as string, id, StringComparison.OrdinalIgnoreCase))
                {
                    _lvTopMenu.Items[i].Selected = true;
                    _lvTopMenu.Items[i].Focused = true;
                    _lvTopMenu.EnsureVisible(i);
                    break;
                }
            }
        }

        void OnRenameTopMenuClick()
        {
            if (_lvTopMenu.SelectedItems.Count == 0) return;
            string id = _lvTopMenu.SelectedItems[0].Tag as string;
            var def = TopMenuCatalog.Find(id);
            if (def == null) return;
            TopMenuEntry target = null;
            foreach (var e in _topMenuDraft) if (string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)) { target = e; break; }
            if (target == null) return;

            string cur = !string.IsNullOrEmpty(target.CustomLabel) ? target.CustomLabel : def.DefaultLabel;
            using (var dlg = new Form())
            {
                UiTheme.ApplyFormBase(dlg);
                dlg.Text = "自定义外置菜单文案";
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false; dlg.MinimizeBox = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.ClientSize = new Size(390, 128);

                var lbl = new Label { Location = new Point(14, 14), Size = new Size(362, 20), Text = "显示名称（留空则恢复默认「" + def.DefaultLabel + "」）：" };
                var txt = new TextBox { Location = new Point(14, 40), Size = new Size(362, 24), Text = cur };
                var btnOk = UiTheme.CreateButton("确定", 206, 80, 80, 30, UiTheme.Primary, Color.White, true);
                btnOk.DialogResult = DialogResult.OK;
                var btnCancel = UiTheme.CreateButton("取消", 296, 80, 80, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
                btnCancel.DialogResult = DialogResult.Cancel;
                dlg.Controls.AddRange(new Control[] { lbl, txt, btnOk, btnCancel });
                dlg.AcceptButton = btnOk; dlg.CancelButton = btnCancel;
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    string val = (txt.Text ?? "").Trim();
                    target.CustomLabel = (string.IsNullOrEmpty(val) || val == def.DefaultLabel) ? null : val;
                    RefreshTopMenuList();
                }
            }
        }

        void UpdateTopMenuPreview()
        {
            if (_lblTopMenuPreview == null) return;
            var lines = new System.Collections.Generic.List<string> { "右键菜单工具箱  >" };
            foreach (var e in _topMenuDraft)
            {
                if (!e.Enabled) continue;
                var def = TopMenuCatalog.Find(e.Id);
                if (def == null) continue;
                string label = !string.IsNullOrEmpty(e.CustomLabel) ? e.CustomLabel.Trim() : def.DefaultLabel;
                lines.Add(label + "   [" + def.ScopeText() + "]");
            }
            if (lines.Count == 1) lines.Add("（当前未外置任何独立条目，仅保留级联菜单）");
            _lblTopMenuPreview.Text = string.Join("   |   ", lines.ToArray());
        }

        void BuildHotkeysTab(TabPage tab)
        {
            var card = new Panel { Location = new Point(8, 8), Size = new Size(714, 412), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, BackColor = UiTheme.CardBg };
            card.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card.ClientRectangle, UiTheme.CardBorder, 6);
            card.Resize += (s, e) => card.Invalidate();

            var lblH = new Label { Location = new Point(14, 10), Size = new Size(680, 20), Font = UiTheme.FontBold(9.5F), ForeColor = UiTheme.Primary, Text = "⌨ 全局快捷键配置（支持 F1~F12 单键如 F10，或 Ctrl / Alt / Shift 组合键）" };
            card.Controls.Add(lblH);

            string[] keys   = { "open_center", "copy", "cut", "paste", "undo", "unlock", "shred", "music_rec" };
            string[] labels = {
                "🧰 一键打开工具箱控制中心:",
                "⚡ 极速复制（记录选中项）:",
                "⚡ 极速剪切（记录选中项）:",
                "⚡ 极速粘贴（入本地泳道）:",
                "↩ 撤销上次复制 / 移动:",
                "🔓 一键解除占用（静默直通）:",
                "💥 一键解锁并粉碎（带确认）:",
                "🎵 听歌识曲（声卡/麦克风）:"
            };

            for (int i = 0; i < keys.Length; i++)
            {
                int y = 38 + i * 34;
                string k = keys[i];
                Color col = i == 0 ? UiTheme.Primary : (i == 5 || i == 6 ? UiTheme.Danger : (i == 7 ? UiTheme.Teal : UiTheme.TextMain));
                var lbl = new Label { Location = new Point(16, y + 3), Size = new Size(210, 20), Text = labels[i], ForeColor = col, Font = (i == 0 ? UiTheme.FontBold(8.8F) : UiTheme.FontRegular(8.8F)) };
                var tb = new TextBox { Location = new Point(232, y), Size = new Size(364, 23), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, ReadOnly = true, Tag = k, Text = _hkDraft[k].Display(), BackColor = Color.FromArgb(249, 250, 252) };
                tb.GotFocus += (s, e) => { ((TextBox)s).Text = "请按下 F1~F12 或组合键…"; };
                tb.LostFocus += (s, e) => { var b = (TextBox)s; b.Text = _hkDraft[(string)b.Tag].Display(); };
                tb.KeyDown += OnHotkeyKeyDown;

                var btnClr = UiTheme.CreateButton("清除", 606, y - 1, 90, 25, UiTheme.BtnNeutral, UiTheme.TextMain, false);
                btnClr.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                btnClr.Click += (s, e) => { _hkDraft[k] = HotkeyBinding.Make(0, 0); _hkBoxes[k].Text = _hkDraft[k].Display(); };

                _hkBoxes[k] = tb;
                card.Controls.AddRange(new Control[] { lbl, tb, btnClr });
            }

            _chkExplorerCtrlTakeover = new CheckBox
            {
                Location = new Point(16, 316),
                Size = new Size(680, 22),
                Font = UiTheme.FontBold(8.6F),
                ForeColor = UiTheme.Teal,
                Checked = _editing.Settings.EnableExplorerCtrlTakeover,
                Text = "⚡ 智能接管资源管理器原生 Ctrl+C/X/V/Z/Y（仅文件列表生效，重命名/其他软件 100% 放行）"
            };

            var btnReset = UiTheme.CreateButton("恢复默认快捷键", 16, 348, 138, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnReset.Click += (s, e) =>
            {
                _hkDraft["open_center"] = HotkeyBinding.Make(0, 121); // F10
                _hkDraft["copy"]   = HotkeyBinding.Make(1, (uint)'C');
                _hkDraft["cut"]    = HotkeyBinding.Make(1, (uint)'X');
                _hkDraft["paste"]  = HotkeyBinding.Make(1, (uint)'V');
                _hkDraft["undo"]   = HotkeyBinding.Make(0, 0);
                _hkDraft["unlock"] = HotkeyBinding.Make(1, (uint)'U');
                _hkDraft["shred"]  = HotkeyBinding.Make(5, (uint)'D');
                _hkDraft["music_rec"] = HotkeyBinding.Make(1, (uint)'M');
                foreach (var kv in _hkBoxes) kv.Value.Text = _hkDraft[kv.Key].Display();
            };

            var lblTip = new Label
            {
                Location = new Point(166, 346),
                Size = new Size(530, 42),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.0F),
                ForeColor = UiTheme.TextSub,
                Text = "提示：单键支持 F1~F12（如默认 F10 一键呼出控制中心）、Pause、ScrollLock；普通字母数字键需搭配 Ctrl/Alt/Shift 以免影响打字。"
            };

            card.Controls.AddRange(new Control[] { _chkExplorerCtrlTakeover, btnReset, lblTip });
            tab.Controls.Add(card);
        }

        void OnHotkeyKeyDown(object sender, KeyEventArgs e)
        {
            var tb = (TextBox)sender;
            string name = (string)tb.Tag;
            if (e.KeyCode == Keys.Menu || e.KeyCode == Keys.ShiftKey || e.KeyCode == Keys.ControlKey ||
                e.KeyCode == Keys.LWin || e.KeyCode == Keys.RWin) return;

            uint mod = 0;
            if ((e.Modifiers & Keys.Alt) != 0) mod |= 1;
            if ((e.Modifiers & Keys.Control) != 0) mod |= 2;
            if ((e.Modifiers & Keys.Shift) != 0) mod |= 4;
            uint vk = (uint)e.KeyCode;
            if (mod == 0 && !HotkeyBinding.IsSingleAllowedVk(vk))
            {
                MessageBox.Show("普通字母/数字键必须带 Ctrl / Alt / Shift 之一，避免干扰正常打字。\n（F1~F12、Pause、ScrollLock 可直接单键绑定，例如 F10）", "快捷键提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                tb.Text = _hkDraft[name].Display();
                return;
            }
            if (mod == 2 && (vk == 'C' || vk == 'X' || vk == 'V' || vk == 'Z'))
            {
                if (MessageBox.Show("该组合会抢占 Windows 原生复制/剪切/粘贴/撤销，确定使用吗？", "警告", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.No)
                {
                    tb.Text = _hkDraft[name].Display();
                    return;
                }
            }
            foreach (var kv in _hkDraft)
            {
                if (kv.Key == name) continue;
                if (kv.Value.Assigned && kv.Value.Mod == mod && kv.Value.Vk == vk)
                {
                    MessageBox.Show("该快捷键已被另一项功能占用，请换一个组合。", "快捷键冲突", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    tb.Text = _hkDraft[name].Display();
                    return;
                }
            }
            _hkDraft[name] = HotkeyBinding.Make(mod, vk);
            tb.Text = _hkDraft[name].Display();
            e.SuppressKeyPress = true;
        }

        void BuildCloudTab(TabPage tab)
        {
            var card = new Panel { Location = new Point(8, 8), Size = new Size(714, 434), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, BackColor = UiTheme.CardBg };
            card.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card.ClientRectangle, UiTheme.CardBorder, 6);
            card.Resize += (s, e) => card.Invalidate();

            var lblH = new Label { Location = new Point(14, 10), Size = new Size(684, 22), Font = UiTheme.FontBold(9.8F), ForeColor = UiTheme.Primary, Text = "☁ 云分享 S3 对象存储桶（用于右键上传视频/文件生成分享链接 · 支持多服务商独立档案）" };
            var lblScopeNote = new Label { Location = new Point(14, 32), Size = new Size(684, 18), Font = UiTheme.FontRegular(8.1F), ForeColor = UiTheme.TextSub, Text = "区分说明：本页用于云端文件外链分享；配置加密云同步与 WebDAV / Google Drive / OneDrive 账号请在「🔑 配置同步与账号」页配置。" };

            var lblPro = new Label { Location = new Point(14, 58), Size = new Size(116, 22), Text = "云服务商预设:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboProvider = new ComboBox { Location = new Point(134, 56), Size = new Size(560, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, DropDownStyle = ComboBoxStyle.DropDownList };
            _suppressProviderChange = true;
            int proIdx = 0;
            for (int i = 0; i < CloudProviders.Presets.Length; i++)
            {
                _cboProvider.Items.Add(CloudProviders.Presets[i].DisplayName);
                if (string.Equals(CloudProviders.Presets[i].Id, _editing.CloudProvider, StringComparison.OrdinalIgnoreCase)) proIdx = i;
            }
            _cboProvider.SelectedIndex = proIdx;
            _suppressProviderChange = false;
            _cboProvider.SelectedIndexChanged += OnProviderPresetChanged;

            AddRow(card, "桶名 (Bucket):", 88, out _txtBucket, _editing.Bucket);
            AddRow(card, "Access Key ID:", 118, out _txtAccessKey, _editing.AccessKey);

            var lblSk = new Label { Location = new Point(14, 150), Size = new Size(116, 22), Text = "Secret Key:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtSecretKey = new TextBox { Location = new Point(134, 148), Size = new Size(488, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, UseSystemPasswordChar = true, Text = _editing.SecretKey ?? "" };
            _chkShowSecret = new CheckBox { Location = new Point(630, 150), Size = new Size(66, 20), Anchor = AnchorStyles.Top | AnchorStyles.Right, Text = "显示", ForeColor = UiTheme.TextSub };
            _chkShowSecret.CheckedChanged += (s, e) => _txtSecretKey.UseSystemPasswordChar = !_chkShowSecret.Checked;
            card.Controls.AddRange(new Control[] { lblSk, _txtSecretKey, _chkShowSecret });

            AddRow(card, "Endpoint 地址:", 178, out _txtEndpoint, _editing.Endpoint);

            // 拆分为两行宽松布局，避免 Region / 配额 / 保留天数挤在一行
            var lblReg = new Label { Location = new Point(14, 210), Size = new Size(116, 22), Text = "Region 区域:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtRegion = new TextBox { Location = new Point(134, 208), Size = new Size(180, 24), Text = _editing.Region ?? "auto" };

            var lblQuota = new Label { Location = new Point(332, 210), Size = new Size(122, 22), Text = "空间配额(GB,0无):", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _numQuotaGb = new NumericUpDown { Location = new Point(458, 208), Size = new Size(92, 24), Minimum = 0, Maximum = 100000, DecimalPlaces = 0, Value = Math.Max(0, Math.Min(100000, (decimal)_editing.CloudQuotaGb)) };

            var lblDays = new Label { Location = new Point(14, 242), Size = new Size(116, 22), Text = "默认保留天数:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboDefaultDays = new ComboBox { Location = new Point(134, 240), Size = new Size(120, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboDefaultDays.Items.AddRange(new object[] { "1 天", "3 天", "7 天", "30 天", "永久保留" });
            switch (_editing.DefaultDays)
            {
                case 0: _cboDefaultDays.SelectedIndex = 4; break;
                case 1: _cboDefaultDays.SelectedIndex = 0; break;
                case 3: _cboDefaultDays.SelectedIndex = 1; break;
                case 30: _cboDefaultDays.SelectedIndex = 3; break;
                default: _cboDefaultDays.SelectedIndex = 2; break;
            }

            _chkPathStyle = new CheckBox
            {
                Location = new Point(268, 242),
                Size = new Size(428, 22),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                ForeColor = UiTheme.TextMain,
                Text = "Path-Style 寻址（Altare / 甲骨文 / R2 / MinIO 勾；AWS/OSS 取消）",
                Checked = _editing.CloudPathStyle
            };

            var lblMode = new Label { Location = new Point(14, 274), Size = new Size(116, 22), Text = "分享链接样式:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboShortMode = new ComboBox { Location = new Point(134, 272), Size = new Size(560, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, DropDownStyle = ComboBoxStyle.DropDownList };
            _cboShortMode.Items.AddRange(new object[]
            {
                "原生 S3 预签名链接（国内 5G / 微信直连最稳 · 最长 7 天）",
                "自建 Cloudflare Worker 域名（短链 + 长期/30天有效 + 播放器）",
                "公用短链服务（is.gd / tinyurl，微信可能拦截）"
            });
            if (string.Equals(_editing.ShortLinkMode, "worker", StringComparison.OrdinalIgnoreCase)) _cboShortMode.SelectedIndex = 1;
            else if (string.Equals(_editing.ShortLinkMode, "shortener", StringComparison.OrdinalIgnoreCase)) _cboShortMode.SelectedIndex = 2;
            else _cboShortMode.SelectedIndex = 0;
            _cboShortMode.SelectedIndexChanged += (s, e) => UpdateWorkerFields();

            var lblW = new Label { Location = new Point(14, 306), Size = new Size(116, 22), Text = "Worker 域名:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtWorkerUrl = new TextBox { Location = new Point(134, 304), Size = new Size(416, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, Text = _editing.WorkerBaseUrl ?? "" };
            _chkWorkerRaw = new CheckBox { Location = new Point(560, 306), Size = new Size(134, 20), Anchor = AnchorStyles.Top | AnchorStyles.Right, Text = "直出流 (/raw/)", ForeColor = UiTheme.TextSub, Checked = _editing.WorkerRawMode };

            _lblProviderTip = new Label
            {
                Location = new Point(14, 338),
                Size = new Size(680, 56),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.1F),
                ForeColor = UiTheme.TextSub,
                Text = CloudProviders.Presets[proIdx].Tip + "\n密钥保存：" + AppPaths.GetPreferredSecretPath()
            };

            var lnkEnc = new LinkLabel
            {
                Location = new Point(14, 400),
                Size = new Size(680, 20),
                Font = UiTheme.FontRegular(8.3F),
                Text = "🔐 需要导入 / 导出多云商 S3 加密密钥包 (config.enc)？点击直达「🔑 配置同步与账号」页"
            };
            lnkEnc.LinkClicked += (s, e) => { if (_tabs != null && _tabs.TabPages.Count > 5) _tabs.SelectedIndex = 5; };

            card.Controls.AddRange(new Control[]
            {
                lblH, lblScopeNote, lblPro, _cboProvider, lblReg, _txtRegion, lblQuota, _numQuotaGb, lblDays, _cboDefaultDays,
                _chkPathStyle, lblMode, _cboShortMode, lblW, _txtWorkerUrl, _chkWorkerRaw, _lblProviderTip, lnkEnc
            });
            tab.Controls.Add(card);
        }

        void StashActiveProfileFromUi()
        {
            if (string.IsNullOrEmpty(_activeProviderId) || _txtBucket == null) return;
            int[] daysMap = { 1, 3, 7, 30, 0 };
            string[] shortMap = { "presigned", "worker", "shortener" };
            _profileDrafts[_activeProviderId] = new CloudProviderProfile
            {
                ProviderId = _activeProviderId,
                Bucket = (_txtBucket.Text ?? "").Trim(),
                AccessKey = (_txtAccessKey.Text ?? "").Trim(),
                SecretKey = (_txtSecretKey.Text ?? "").Trim(),
                Endpoint = (_txtEndpoint.Text ?? "").Trim(),
                Region = (_txtRegion.Text ?? "").Trim(),
                PathStyle = _chkPathStyle.Checked,
                QuotaGb = (double)_numQuotaGb.Value,
                DefaultDays = daysMap[Math.Max(0, Math.Min(4, _cboDefaultDays.SelectedIndex))],
                ShortLinkMode = shortMap[Math.Max(0, Math.Min(2, _cboShortMode.SelectedIndex))],
                WorkerBaseUrl = (_txtWorkerUrl.Text ?? "").Trim(),
                WorkerRawMode = _chkWorkerRaw.Checked
            };
        }

        void OnProviderPresetChanged(object sender, EventArgs e)
        {
            if (_suppressProviderChange) return;
            // 先把切换前那个云商的文本框内容存进各自档案，避免覆盖或丢失
            StashActiveProfileFromUi();

            var preset = CloudProviders.Presets[Math.Max(0, Math.Min(CloudProviders.Presets.Length - 1, _cboProvider.SelectedIndex))];
            _activeProviderId = preset.Id.ToLowerInvariant();

            CloudProviderProfile saved;
            _profileDrafts.TryGetValue(_activeProviderId, out saved);

            if (saved != null)
            {
                _txtBucket.Text = saved.Bucket ?? "";
                _txtAccessKey.Text = saved.AccessKey ?? "";
                _txtSecretKey.Text = saved.SecretKey ?? "";
                _txtEndpoint.Text = !string.IsNullOrEmpty(saved.Endpoint) ? saved.Endpoint : (preset.Id == "altare" ? preset.EndpointHint : "");
                _txtRegion.Text = !string.IsNullOrEmpty(saved.Region) ? saved.Region : preset.DefaultRegion;
                _chkPathStyle.Checked = saved.PathStyle.HasValue ? saved.PathStyle.Value : preset.DefaultPathStyle;
                _numQuotaGb.Value = Math.Max(0, Math.Min(100000, (decimal)(saved.QuotaGb ?? preset.DefaultQuotaGb)));
                int days = saved.DefaultDays.HasValue ? saved.DefaultDays.Value : preset.DefaultDays;
                SetDaysCombo(days);
                string sm = saved.ShortLinkMode ?? "presigned";
                _cboShortMode.SelectedIndex = string.Equals(sm, "worker", StringComparison.OrdinalIgnoreCase) ? 1 : (string.Equals(sm, "shortener", StringComparison.OrdinalIgnoreCase) ? 2 : 0);
                _txtWorkerUrl.Text = saved.WorkerBaseUrl ?? "";
                _chkWorkerRaw.Checked = saved.WorkerRawMode;
            }
            else
            {
                // 该云商尚未配置过，清空旧平台的 Bucket/AK/SK 并填入当前平台默认参数
                _txtBucket.Text = "";
                _txtAccessKey.Text = "";
                _txtSecretKey.Text = "";
                _txtEndpoint.Text = preset.Id == "altare" ? preset.EndpointHint : "";
                _txtRegion.Text = preset.DefaultRegion;
                _chkPathStyle.Checked = preset.DefaultPathStyle;
                _numQuotaGb.Value = (decimal)preset.DefaultQuotaGb;
                SetDaysCombo(preset.DefaultDays);
                _cboShortMode.SelectedIndex = 0;
                _txtWorkerUrl.Text = "";
                _chkWorkerRaw.Checked = false;
            }

            UiTheme.SetPlaceholder(_txtEndpoint, preset.EndpointHint);
            UpdateWorkerFields();
            _lblProviderTip.Text = preset.Tip + "\n各云服务商凭证独立保存 · 文件：" + AppPaths.GetPreferredSecretPath();
        }

        void SetDaysCombo(int days)
        {
            switch (days)
            {
                case 0: _cboDefaultDays.SelectedIndex = 4; break;
                case 1: _cboDefaultDays.SelectedIndex = 0; break;
                case 3: _cboDefaultDays.SelectedIndex = 1; break;
                case 30: _cboDefaultDays.SelectedIndex = 3; break;
                default: _cboDefaultDays.SelectedIndex = 2; break;
            }
        }

        void BuildFfmpegNetTab(TabPage tab)
        {
            var cardFf = new Panel { Location = new Point(8, 8), Size = new Size(714, 178), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, BackColor = UiTheme.CardBg };
            cardFf.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, cardFf.ClientRectangle, UiTheme.CardBorder, 6);
            cardFf.Resize += (s, e) => cardFf.Invalidate();

            var lblH = new Label { Location = new Point(14, 10), Size = new Size(680, 22), Font = UiTheme.FontBold(9.8F), ForeColor = UiTheme.Purple, Text = "🎬 FFmpeg 视频压缩配置" };
            var lblP = new Label { Location = new Point(14, 42), Size = new Size(116, 22), Text = "ffmpeg.exe 路径:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtFfmpegPath = new TextBox { Location = new Point(134, 40), Size = new Size(418, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, Text = _editing.FfmpegPath ?? "" };
            _txtFfmpegPath.TextChanged += (s, e) => UpdateFfmpegHint();

            var btnBrowse = UiTheme.CreateButton("浏览...", 560, 39, 64, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnBrowse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnBrowse.Click += (s, e) =>
            {
                using (var ofd = new OpenFileDialog { Title = "选择 ffmpeg.exe", Filter = "ffmpeg.exe|ffmpeg.exe|*.exe|*.exe" })
                    if (ofd.ShowDialog(this) == DialogResult.OK) _txtFfmpegPath.Text = ofd.FileName;
            };
            var btnAuto = UiTheme.CreateButton("自动找", 630, 39, 64, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnAuto.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnAuto.Click += (s, e) =>
            {
                string f = FfmpegCompressor.FindFfmpeg("");
                if (!string.IsNullOrEmpty(f)) { _txtFfmpegPath.Text = f; UpdateFfmpegHint(); }
                else ModernDialog.Show(this, "未找到 FFmpeg", "未在常见路径找到 ffmpeg.exe，可运行：\nwinget install Gyan.FFmpeg", ModernDialogType.Info, "winget install Gyan.FFmpeg");
            };

            _lblFfmpegState = new Label { Location = new Point(134, 68), Size = new Size(560, 18), Font = UiTheme.FontRegular(8.1F) };
            _chkFfmpegDefault = new CheckBox { Location = new Point(14, 98), Size = new Size(230, 22), Text = "默认勾选「FFmpeg 压缩后上传」", Checked = _editing.FfmpegDefaultEnabled };
            var lblPre = new Label { Location = new Point(252, 100), Size = new Size(68, 20), Text = "默认预设:", ForeColor = UiTheme.TextSub };
            _cboFfmpegPreset = new ComboBox { Location = new Point(324, 97), Size = new Size(370, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, DropDownStyle = ComboBoxStyle.DropDownList };
            int ps = 0;
            for (int i = 0; i < FfmpegCompressor.Presets.Length; i++)
            {
                _cboFfmpegPreset.Items.Add(FfmpegCompressor.Presets[i].Name);
                if (string.Equals(FfmpegCompressor.Presets[i].Id, _editing.FfmpegPreset, StringComparison.OrdinalIgnoreCase)) ps = i;
            }
            _cboFfmpegPreset.SelectedIndex = ps;

            var lnkWinget = new LinkLabel { Location = new Point(14, 140), Size = new Size(660, 20), Font = UiTheme.FontRegular(8.2F), Text = "没有 FFmpeg？点击复制一键安装命令：winget install Gyan.FFmpeg" };
            lnkWinget.LinkClicked += (s, e) => { if (UiTheme.CopyTextSafe("winget install Gyan.FFmpeg")) lnkWinget.Text = "✔ 已复制命令：winget install Gyan.FFmpeg"; };

            cardFf.Controls.AddRange(new Control[] { lblH, lblP, _txtFfmpegPath, btnBrowse, btnAuto, _lblFfmpegState, _chkFfmpegDefault, lblPre, _cboFfmpegPreset, lnkWinget });

            var cardNet = new Panel { Location = new Point(8, 194), Size = new Size(714, 118), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, BackColor = UiTheme.CardBg };
            cardNet.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, cardNet.ClientRectangle, UiTheme.CardBorder, 6);
            cardNet.Resize += (s, e) => cardNet.Invalidate();

            var lblNH = new Label { Location = new Point(14, 10), Size = new Size(680, 22), Font = UiTheme.FontBold(9.8F), ForeColor = UiTheme.Success, Text = "🌐 云端上传网络与并发设置" };
            _chkBypassProxy = new CheckBox { Location = new Point(16, 40), Size = new Size(680, 24), Text = "强制直连云端 S3（忽略 Windows 系统代理，适合对比直连与代理速度）", Checked = _editing.BypassSystemProxy };
            var lblPar = new Label { Location = new Point(16, 74), Size = new Size(106, 22), Text = "分片并发线程数:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboParallel = new ComboBox { Location = new Point(126, 72), Size = new Size(210, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboParallel.Items.AddRange(new object[] { "4 线程（均衡）", "6 线程（跨境加速）", "8 线程（高并发）" });
            if (_editing.ParallelParts >= 8) _cboParallel.SelectedIndex = 2;
            else if (_editing.ParallelParts >= 6) _cboParallel.SelectedIndex = 1;
            else _cboParallel.SelectedIndex = 0;

            cardNet.Controls.AddRange(new Control[] { lblNH, _chkBypassProxy, lblPar, _cboParallel });

            var cardUpd = new Panel { Location = new Point(8, 320), Size = new Size(714, 88), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, BackColor = UiTheme.CardBg };
            cardUpd.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, cardUpd.ClientRectangle, UiTheme.CardBorder, 6);
            cardUpd.Resize += (s, e) => cardUpd.Invalidate();
            var lblUH = new Label
            {
                Location = new Point(14, 10), Size = new Size(520, 22),
                Font = UiTheme.FontBold(9.8F), ForeColor = UiTheme.Primary,
                Text = string.Format("🔄 软件版本与 GitHub 自动更新（当前 v{0}）", AppVersionInfo.Version)
            };
            var btnCheckNow = UiTheme.CreateButton("🔄 立即检查更新", 572, 8, 126, 28, UiTheme.PrimarySoft, UiTheme.Primary, true);
            btnCheckNow.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnCheckNow.Click += (s, e) =>
            {
                btnCheckNow.Enabled = false;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { AutoUpdateEngine.CheckAndShowDialog(this, false); }
                    finally { if (!IsDisposed && IsHandleCreated) BeginInvoke((Action)(() => btnCheckNow.Enabled = true)); }
                });
            };
            _chkAutoUpdate = new CheckBox
            {
                Location = new Point(16, 44), Size = new Size(680, 24),
                Text = string.Format("启动控制中心时每日静默检查 {0}/{1} 新版本（校验 SHA-256，保留全部配置）",
                    AppVersionInfo.RepoOwner, AppVersionInfo.RepoName),
                Checked = !_editing.Settings.AutoCheckUpdates.HasValue || _editing.Settings.AutoCheckUpdates.Value
            };
            cardUpd.Controls.AddRange(new Control[] { lblUH, btnCheckNow, _chkAutoUpdate });

            var cardMr = new Panel { Location = new Point(8, 416), Size = new Size(714, 186), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, BackColor = UiTheme.CardBg };
            cardMr.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, cardMr.ClientRectangle, UiTheme.CardBorder, 6);
            cardMr.Resize += (s, e) => cardMr.Invalidate();

            string mrExe = MusicRecService.FindEngineExe();
            var lblMrH = new Label
            {
                Location = new Point(14, 10), Size = new Size(510, 22),
                Font = UiTheme.FontBold(9.8F), ForeColor = UiTheme.Teal,
                Text = "🎵 听歌识曲（网易云 + Shazam · 侧车引擎" + (string.IsNullOrEmpty(mrExe) ? "未安装）" : "已就绪）")
            };
            var btnMrHist = UiTheme.CreateButton("📜 识曲历史", 572, 8, 126, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnMrHist.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnMrHist.Click += (s, e) => { using (var h = new MusicRecHistoryForm()) h.ShowDialog(this); };

            _chkMusicRecEnable = new CheckBox
            {
                Location = new Point(16, 38), Size = new Size(340, 22),
                Text = "启用听歌识曲功能（音视频右键 / 托盘 / 热键）",
                Checked = _editing.Settings.EnableMusicRec
            };
            _chkMusicRecSaveHistory = new CheckBox
            {
                Location = new Point(368, 38), Size = new Size(320, 22),
                Text = "自动保存识别历史至 toolbox_audit.db",
                Checked = _editing.Settings.MusicRecSaveHistory
            };

            var lblMrEng = new Label { Location = new Point(16, 70), Size = new Size(74, 22), Text = "引擎策略:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboMusicRecEngines = new ComboBox { Location = new Point(92, 68), Size = new Size(256, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboMusicRecEngines.Items.AddRange(new object[] { "双引擎并发（推荐）", "网易云优先，未中再补 Shazam", "仅网易云音乐", "仅 Shazam" });
            string curEng = (_editing.Settings.MusicRecEngines ?? "both_parallel").ToLowerInvariant();
            _cboMusicRecEngines.SelectedIndex = curEng == "ncm_first" ? 1 : (curEng == "ncm_only" ? 2 : (curEng == "shazam_only" ? 3 : 0));

            var lblMrSrc = new Label { Location = new Point(368, 70), Size = new Size(74, 22), Text = "默认音源:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboMusicRecSource = new ComboBox { Location = new Point(444, 68), Size = new Size(254, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, DropDownStyle = ComboBoxStyle.DropDownList };
            _cboMusicRecSource.Items.AddRange(new object[] { "仅系统声卡内录（默认 · 推荐）", "自动（声卡内录 → 无声回退麦克风）", "仅麦克风输入" });
            string curSrc = (_editing.Settings.MusicRecSourceMode ?? "loopback_only").ToLowerInvariant();
            _cboMusicRecSource.SelectedIndex = curSrc == "auto" ? 1 : (curSrc == "mic_only" ? 2 : 0);

            var lblSil = new Label { Location = new Point(16, 104), Size = new Size(126, 22), Text = "无声回退阈值 (秒):", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _numMusicRecSilence = new NumericUpDown
            {
                Location = new Point(144, 102), Size = new Size(72, 24),
                DecimalPlaces = 1, Increment = 0.5M, Minimum = 0.8M, Maximum = 8.0M,
                Value = Math.Max(0.8M, Math.Min(8.0M, (decimal)(_editing.Settings.MusicRecSilenceFallbackSec > 0 ? _editing.Settings.MusicRecSilenceFallbackSec : 2.0)))
            };

            var lblMax = new Label { Location = new Point(242, 104), Size = new Size(118, 22), Text = "最大录制时长 (秒):", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _numMusicRecMaxSec = new NumericUpDown
            {
                Location = new Point(362, 102), Size = new Size(72, 24),
                Minimum = 6, Maximum = 15,
                Value = Math.Max(6, Math.Min(15, _editing.Settings.MusicRecMaxSec > 0 ? _editing.Settings.MusicRecMaxSec : 15))
            };

            _chkMusicRecShazamProxy = new CheckBox
            {
                Location = new Point(16, 136), Size = new Size(340, 22),
                Text = "Shazam 允许 ProxyHub 代理兜底（直连优先）",
                Checked = _editing.Settings.MusicRecShazamUseProxy
            };
            _chkMusicRecNcmProxy = new CheckBox
            {
                Location = new Point(368, 136), Size = new Size(320, 22),
                Text = "网易云也走代理（通常建议直连不勾选）",
                Checked = _editing.Settings.MusicRecNcmUseProxy
            };

            var lblMrTip = new Label
            {
                Location = new Point(16, 162), Size = new Size(680, 18),
                Font = UiTheme.FontRegular(7.9F), ForeColor = UiTheme.TextSub,
                Text = "提示：仅在本地生成指纹上传，不保留原录音；网易云/Shazam 为非官方社区接口，仅供个人学习自用。"
            };

            cardMr.Controls.AddRange(new Control[]
            {
                lblMrH, btnMrHist, _chkMusicRecEnable, _chkMusicRecSaveHistory,
                lblMrEng, _cboMusicRecEngines, lblMrSrc, _cboMusicRecSource,
                lblSil, _numMusicRecSilence, lblMax, _numMusicRecMaxSec,
                _chkMusicRecShazamProxy, _chkMusicRecNcmProxy, lblMrTip
            });

            tab.Controls.AddRange(new Control[] { cardFf, cardNet, cardUpd, cardMr });
        }

        void AddRow(Panel parent, string label, int y, out TextBox txt, string val)
        {
            var lbl = new Label { Location = new Point(14, y + 2), Size = new Size(116, 22), Text = label, ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            txt = new TextBox { Location = new Point(134, y), Size = new Size(560, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, Text = val ?? "" };
            parent.Controls.AddRange(new Control[] { lbl, txt });
        }

        void UpdateWorkerFields()
        {
            bool isW = (_cboShortMode.SelectedIndex == 1);
            _txtWorkerUrl.Enabled = isW;
            _chkWorkerRaw.Enabled = isW;
        }

        void UpdateFfmpegHint()
        {
            string found = FfmpegCompressor.FindFfmpeg(_txtFfmpegPath.Text.Trim());
            if (!string.IsNullOrEmpty(found))
            {
                _lblFfmpegState.ForeColor = UiTheme.Success;
                _lblFfmpegState.Text = "✔ 可用：" + FormatUtil.Ellipsis(found, 58);
            }
            else
            {
                _lblFfmpegState.ForeColor = UiTheme.Warning;
                _lblFfmpegState.Text = "⚠ 未检测到 ffmpeg.exe（不影响本地复制与视频直传）";
            }
        }

        AppConfig CollectConfig()
        {
            int[] daysMap = { 1, 3, 7, 30, 0 };
            int[] parMap = { 4, 6, 8 };
            string[] shortMap = { "presigned", "worker", "shortener" };

            var cfg = _editing.Clone();
            cfg.Settings.EnableFastCopy = _chkModFastCopy.Checked;
            cfg.LocalUseFgWindow = _chkLocalFgWindow.Checked;
            cfg.Settings.EnableAltare = _chkModAltare.Checked;
            cfg.Settings.EnableUnlocker = _chkModUnlocker.Checked;
            cfg.Settings.EnableQuickTools = _chkModQuick.Checked;
            cfg.Settings.TopMenuItems = new System.Collections.Generic.List<TopMenuEntry>();
            foreach (var e in _topMenuDraft) cfg.Settings.TopMenuItems.Add(e.Clone());
            cfg.Settings.TopMenuInit = true;
            cfg.EnableTopCopyPath = _chkTopCopyPath.Checked;
            cfg.Settings.EnableFastCopyHotkeys = _chkFastCopyHotkeys.Checked;
            cfg.Settings.EnableExplorerCtrlTakeover = _chkExplorerCtrlTakeover != null && _chkExplorerCtrlTakeover.Checked;
            cfg.Settings.EnableClipGuard = _chkClipGuard.Checked;
            cfg.Settings.ClipGuardInit = true;
            cfg.Settings.HotkeysV2Init = true;
            cfg.Settings.CloudDaysInit = true;
            cfg.Settings.HkCopy   = _hkDraft["copy"].Clone();
            cfg.Settings.HkCut    = _hkDraft["cut"].Clone();
            cfg.Settings.HkPaste  = _hkDraft["paste"].Clone();
            cfg.Settings.HkUndo   = _hkDraft["undo"].Clone();
            cfg.Settings.HkUnlock = _hkDraft["unlock"].Clone();
            cfg.Settings.HkShred  = _hkDraft["shred"].Clone();
            cfg.Settings.HkOpenCenter = _hkDraft["open_center"].Clone();
            cfg.Settings.HkOpenCenterInit = true;
            cfg.Settings.HkMusicRec = _hkDraft["music_rec"].Clone();
            cfg.Settings.HkMusicRecInit = true;
            cfg.DaemonAutoCopy = _chkDaemonAutoCopy.Checked;

            StashActiveProfileFromUi();
            var preset = CloudProviders.Presets[Math.Max(0, Math.Min(CloudProviders.Presets.Length - 1, _cboProvider.SelectedIndex))];
            cfg.CloudProvider = preset.Id;
            cfg.CloudPathStyle = _chkPathStyle.Checked;
            cfg.CloudQuotaGb = (double)_numQuotaGb.Value;
            cfg.Bucket = _txtBucket.Text.Trim();
            cfg.AccessKey = _txtAccessKey.Text.Trim();
            cfg.SecretKey = _txtSecretKey.Text.Trim();
            cfg.Endpoint = _txtEndpoint.Text.Trim();
            cfg.Region = _txtRegion.Text.Trim();
            cfg.DefaultDays = daysMap[Math.Max(0, Math.Min(4, _cboDefaultDays.SelectedIndex))];
            cfg.ShortLinkMode = shortMap[Math.Max(0, Math.Min(2, _cboShortMode.SelectedIndex))];
            cfg.WorkerBaseUrl = _txtWorkerUrl.Text.Trim();
            cfg.WorkerRawMode = _chkWorkerRaw.Checked;

            cfg.ProviderProfiles.Clear();
            foreach (var kv in _profileDrafts)
                if (kv.Value != null) cfg.ProviderProfiles[kv.Key] = kv.Value.Clone();
            cfg.ProviderProfiles[preset.Id.ToLowerInvariant()] = cfg.SnapshotCurrentProfile();

            cfg.FfmpegPath = _txtFfmpegPath.Text.Trim();
            cfg.FfmpegDefaultEnabled = _chkFfmpegDefault.Checked;
            cfg.FfmpegPreset = FfmpegCompressor.Presets[Math.Max(0, Math.Min(FfmpegCompressor.Presets.Length - 1, _cboFfmpegPreset.SelectedIndex))].Id;
            cfg.BypassSystemProxy = _chkBypassProxy.Checked;
            cfg.ParallelParts = parMap[Math.Max(0, Math.Min(2, _cboParallel.SelectedIndex))];
            if (_chkAutoUpdate != null) cfg.Settings.AutoCheckUpdates = _chkAutoUpdate.Checked;
            if (_chkMusicRecEnable != null)
            {
                string[] mrEngMap = { "both_parallel", "ncm_first", "ncm_only", "shazam_only" };
                string[] mrSrcMap = { "loopback_only", "auto", "mic_only" };
                cfg.Settings.EnableMusicRec = _chkMusicRecEnable.Checked;
                cfg.Settings.MusicRecInit = true;
                cfg.Settings.MusicRecSourceV2Init = true;
                cfg.Settings.MusicRecEngines = mrEngMap[Math.Max(0, Math.Min(3, _cboMusicRecEngines.SelectedIndex))];
                cfg.Settings.MusicRecSourceMode = mrSrcMap[Math.Max(0, Math.Min(2, _cboMusicRecSource.SelectedIndex))];
                cfg.Settings.MusicRecAutoFallbackMic = true;
                cfg.Settings.MusicRecSilenceFallbackSec = (double)_numMusicRecSilence.Value;
                cfg.Settings.MusicRecMaxSec = (int)_numMusicRecMaxSec.Value;
                cfg.Settings.MusicRecShazamUseProxy = _chkMusicRecShazamProxy.Checked;
                cfg.Settings.MusicRecNcmUseProxy = _chkMusicRecNcmProxy.Checked;
                cfg.Settings.MusicRecSaveHistory = _chkMusicRecSaveHistory.Checked;
            }
            cfg.Normalize();
            return cfg;
        }

        void OnTestCloudClick(object sender, EventArgs e)
        {
            // 若当前处于第 6 个页签「🔑 账号与云同步」，直接测试该页当前选中的同步渠道（WebDAV / Google Drive / OneDrive / S3 等）
            if (_tabs != null && _tabs.SelectedIndex == 5 && _cloudSync != null)
            {
                _btnTest.Enabled = false;
                _lblFooterMsg.ForeColor = UiTheme.Primary;
                _lblFooterMsg.Text = "正在测试当前选中的账号/云同步渠道...";
                _cloudSync.RunTestCurrentChannel((ok, msg) =>
                {
                    _btnTest.Enabled = true;
                    _lblFooterMsg.ForeColor = ok ? UiTheme.Success : UiTheme.Danger;
                    _lblFooterMsg.Text = ok ? ("✔ " + msg) : ("❌ 连接失败：" + FormatUtil.Ellipsis(msg, 78));
                });
                return;
            }

            var cfg = CollectConfig();
            if (!cfg.HasCloudCredentials()) { _lblFooterMsg.ForeColor = UiTheme.Danger; _lblFooterMsg.Text = "请先在「云端存储(S3)」页填写 Bucket / AK / SK。"; return; }
            _btnTest.Enabled = false;
            _lblFooterMsg.ForeColor = UiTheme.Primary;
            _lblFooterMsg.Text = "正在测试连接 " + cfg.ProviderShortName + "...";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string msg = new S3Client(cfg).TestConnection();
                    BeginInvoke((Action)(() => { _btnTest.Enabled = true; _lblFooterMsg.ForeColor = UiTheme.Success; _lblFooterMsg.Text = "✔ " + msg; }));
                }
                catch (Exception ex)
                {
                    BeginInvoke((Action)(() => { _btnTest.Enabled = true; _lblFooterMsg.ForeColor = UiTheme.Danger; _lblFooterMsg.Text = "❌ 连接失败：" + FormatUtil.Ellipsis(ex.Message, 74); }));
                }
            });
        }

        void OnImportEncClick(object sender, EventArgs e)
        {
            using (var ofd = new OpenFileDialog
            {
                Title = "选择要导入的加密密钥文件 (config.enc)",
                Filter = "加密密钥包 (*.enc)|*.enc|所有文件|*.*",
                FileName = "config.enc"
            })
            {
                if (ofd.ShowDialog(this) != DialogResult.OK) return;
                if (_editing.HasAnyCloudProfile())
                {
                    var r = MessageBox.Show(
                        "本机已配置云端存储密钥，导入将覆盖现有密钥与已保存的多服务商档案。\n\n确定继续从该文件导入吗？",
                        "覆盖导入确认", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    if (r != DialogResult.Yes) return;
                }

                using (var u = new UnlockForm(ofd.FileName, true))
                {
                    if (u.ShowDialog(this) != DialogResult.OK || u.UnlockedConfig == null) return;
                    var imp = u.UnlockedConfig;
                    _editing.ProviderProfiles.Clear();
                    foreach (var kv in imp.ProviderProfiles)
                        if (kv.Value != null) _editing.ProviderProfiles[kv.Key] = kv.Value.Clone();
                    _editing.CloudProvider = imp.CloudProvider;
                    _editing.Bucket = imp.Bucket;
                    _editing.AccessKey = imp.AccessKey;
                    _editing.SecretKey = imp.SecretKey;
                    _editing.Endpoint = imp.Endpoint;
                    _editing.Region = imp.Region;
                    _editing.DefaultDays = imp.DefaultDays;

                    InitProfileDrafts();
                    _suppressProviderChange = true;
                    int proIdx = 0;
                    for (int i = 0; i < CloudProviders.Presets.Length; i++)
                    {
                        if (string.Equals(CloudProviders.Presets[i].Id, _editing.CloudProvider, StringComparison.OrdinalIgnoreCase))
                        { proIdx = i; break; }
                    }
                    _cboProvider.SelectedIndex = proIdx;
                    _suppressProviderChange = false;

                    _activeProviderId = (_editing.CloudProvider ?? "altare").ToLowerInvariant();
                    _txtBucket.Text = _editing.Bucket ?? "";
                    _txtAccessKey.Text = _editing.AccessKey ?? "";
                    _txtSecretKey.Text = _editing.SecretKey ?? "";
                    _txtEndpoint.Text = _editing.Endpoint ?? "";
                    _txtRegion.Text = _editing.Region ?? "auto";
                    _chkPathStyle.Checked = _editing.CloudPathStyle;
                    _numQuotaGb.Value = Math.Max(0, Math.Min(100000, (decimal)_editing.CloudQuotaGb));
                    SetDaysCombo(_editing.DefaultDays);
                    _lblProviderTip.Text = CloudProviders.Presets[proIdx].Tip + "\n密钥保存：" + AppPaths.GetPreferredSecretPath();

                    _lblFooterMsg.ForeColor = UiTheme.Success;
                    _lblFooterMsg.Text = string.Format("✔ 已导入 {0} 套云商配置档案并写入本机密钥文件！", Math.Max(1, _profileDrafts.Count));
                    ModernDialog.Show(this, "导入成功",
                        string.Format("已从加密文件完整恢复 {0} 套云商密钥档案到本机并刷新当前界面。", Math.Max(1, _profileDrafts.Count)),
                        ModernDialogType.Success);
                }
            }
        }

        void OnExportEncClick(object sender, EventArgs e)
        {
            var cfg = CollectConfig();
            if (!cfg.HasAnyCloudProfile()) { ModernDialog.Show(this, "未填写密钥", "请先填写完整的 Bucket / AK / SK。", ModernDialogType.Warning); return; }
            using (var dlg = new ExportEncDialog(cfg)) dlg.ShowDialog(this);
        }

        void BuildAccountSyncTab(TabPage page)
        {
            // 把「离线密钥包导入/导出 (config.enc)」从拥挤的底栏收口到此页底部卡片
            var encCard = new Panel
            {
                Dock = DockStyle.Top,
                Size = new Size(714, 84),
                BackColor = UiTheme.CardBg,
                Padding = new Padding(10, 8, 10, 8)
            };
            encCard.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, encCard.ClientRectangle, UiTheme.CardBorder, 6);
            encCard.Resize += (s, e) => encCard.Invalidate();

            var lblEncH = new Label
            {
                Location = new Point(14, 10),
                Size = new Size(390, 20),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontBold(9.2F),
                ForeColor = UiTheme.Teal,
                Text = "🔐 离线 S3 多云商密钥包（config.enc · 换机离线迁移）"
            };
            var lblEncSub = new Label
            {
                Location = new Point(14, 34),
                Size = new Size(388, 36),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.1F),
                ForeColor = UiTheme.TextSub,
                Text = "仅导入/导出「☁ 云分享(S3)」的多服务商密钥档案（Altare / R2 / 甲骨文等），采用 PBKDF2 口令加密。"
            };

            _btnImportEnc = UiTheme.CreateButton("📥 导入 config.enc", 412, 24, 138, 34, UiTheme.PrimarySoft, UiTheme.Primary, true);
            _btnImportEnc.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnImportEnc.Click += OnImportEncClick;

            _btnExportEnc = UiTheme.CreateButton("🔐 导出 config.enc", 558, 24, 138, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnExportEnc.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnExportEnc.Click += OnExportEncClick;

            encCard.Controls.AddRange(new Control[] { lblEncH, lblEncSub, _btnImportEnc, _btnExportEnc });

            var spacer = new Panel { Dock = DockStyle.Top, Height = 10, BackColor = UiTheme.Bg };

            _cloudSync = new CloudSyncControl(() => CollectConfig(), ReloadAfterCloudRestore, false)
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(6)
            };
            _cloudSync.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, _cloudSync.ClientRectangle, UiTheme.CardBorder, 6);
            _cloudSync.Resize += (s, e) => _cloudSync.Invalidate();

            // WinForms Dock=Top 后添加的排最上面，所以先加 encCard -> spacer -> _cloudSync
            page.Controls.Add(encCard);
            page.Controls.Add(spacer);
            page.Controls.Add(_cloudSync);
        }

        void ReloadAfterCloudRestore()
        {
            _editing = AppConfig.LoadUnified();
            _chkModFastCopy.Checked = _editing.Settings.EnableFastCopy;
            _chkLocalFgWindow.Checked = _editing.LocalUseFgWindow;
            _chkModAltare.Checked = _editing.Settings.EnableAltare;
            _chkModUnlocker.Checked = _editing.Settings.EnableUnlocker;
            _chkModQuick.Checked = _editing.Settings.EnableQuickTools;
            _chkTopCopyPath.Checked = _editing.EnableTopCopyPath;
            _chkFastCopyHotkeys.Checked = _editing.Settings.EnableFastCopyHotkeys;
            if (_chkExplorerCtrlTakeover != null) _chkExplorerCtrlTakeover.Checked = _editing.Settings.EnableExplorerCtrlTakeover;
            _chkClipGuard.Checked = _editing.Settings.EnableClipGuard;
            _chkDaemonAutoCopy.Checked = _editing.DaemonAutoCopy;

            InitTopMenuDraft();
            InitHotkeyDraft();
            InitProfileDrafts();

            _suppressProviderChange = true;
            int proIdx = 0;
            for (int i = 0; i < CloudProviders.Presets.Length; i++)
            {
                if (string.Equals(CloudProviders.Presets[i].Id, _editing.CloudProvider, StringComparison.OrdinalIgnoreCase))
                { proIdx = i; break; }
            }
            _cboProvider.SelectedIndex = proIdx;
            _suppressProviderChange = false;

            _activeProviderId = (_editing.CloudProvider ?? "altare").ToLowerInvariant();
            _txtBucket.Text = _editing.Bucket ?? "";
            _txtAccessKey.Text = _editing.AccessKey ?? "";
            _txtSecretKey.Text = _editing.SecretKey ?? "";
            _txtEndpoint.Text = _editing.Endpoint ?? "";
            _txtRegion.Text = _editing.Region ?? "auto";
            _chkPathStyle.Checked = _editing.CloudPathStyle;
            _numQuotaGb.Value = Math.Max(0, Math.Min(100000, (decimal)_editing.CloudQuotaGb));
            SetDaysCombo(_editing.DefaultDays);
            _txtWorkerUrl.Text = _editing.WorkerBaseUrl ?? "";
            _chkWorkerRaw.Checked = _editing.WorkerRawMode;
            _txtFfmpegPath.Text = _editing.FfmpegPath ?? "";
            _chkFfmpegDefault.Checked = _editing.FfmpegDefaultEnabled;
            _chkBypassProxy.Checked = _editing.BypassSystemProxy;
            if (_chkAutoUpdate != null) _chkAutoUpdate.Checked = !_editing.Settings.AutoCheckUpdates.HasValue || _editing.Settings.AutoCheckUpdates.Value;
            if (_chkMusicRecEnable != null)
            {
                _chkMusicRecEnable.Checked = _editing.Settings.EnableMusicRec;
                _chkMusicRecSaveHistory.Checked = _editing.Settings.MusicRecSaveHistory;
                _chkMusicRecShazamProxy.Checked = _editing.Settings.MusicRecShazamUseProxy;
                _chkMusicRecNcmProxy.Checked = _editing.Settings.MusicRecNcmUseProxy;
                string mrEng = (_editing.Settings.MusicRecEngines ?? "both_parallel").ToLowerInvariant();
                _cboMusicRecEngines.SelectedIndex = mrEng == "ncm_first" ? 1 : (mrEng == "ncm_only" ? 2 : (mrEng == "shazam_only" ? 3 : 0));
                string mrSrc = (_editing.Settings.MusicRecSourceMode ?? "loopback_only").ToLowerInvariant();
                _cboMusicRecSource.SelectedIndex = mrSrc == "auto" ? 1 : (mrSrc == "mic_only" ? 2 : 0);
                _numMusicRecSilence.Value = Math.Max(0.8M, Math.Min(8.0M, (decimal)(_editing.Settings.MusicRecSilenceFallbackSec > 0 ? _editing.Settings.MusicRecSilenceFallbackSec : 2.0)));
                _numMusicRecMaxSec.Value = Math.Max(6, Math.Min(15, _editing.Settings.MusicRecMaxSec > 0 ? _editing.Settings.MusicRecMaxSec : 15));
            }
            _lblProviderTip.Text = CloudProviders.Presets[proIdx].Tip + "\n密钥保存：" + AppPaths.GetPreferredSecretPath();
            _lblFooterMsg.ForeColor = UiTheme.Success;
            _lblFooterMsg.Text = "✔ 已从云端加密备份恢复全部配置与密钥，并刷新本设置窗口。";
        }

        void OnSaveClick(object sender, EventArgs e)
        {
            // 分步独立保存：避免云同步页/菜单/守护某一步报错连坐导致核心设置丢失
            var warnings = new System.Collections.Generic.List<string>();

            var cfg = CollectConfig();
            try
            {
                cfg.SaveAll();
            }
            catch (Exception ex)
            {
                ModernDialog.Show(this, "保存核心设置失败", ex.Message, ModernDialogType.Error);
                return;
            }

            if (_cloudSync != null)
            {
                try { _cloudSync.SaveInputs(); }
                catch (Exception ex) { warnings.Add("账号与同步配置保存异常：" + ex.Message); }
            }

            try
            {
                RegistryMenuManager.ApplyMenus(cfg.Settings, Application.ExecutablePath);
            }
            catch (Exception ex) { warnings.Add("右键菜单注册刷新异常：" + ex.Message); }

            try
            {
                if (DaemonClient.IsDaemonRunning())
                    DaemonClient.SendCommand(new DaemonCommand { Action = "reload_config" }, false);
            }
            catch (Exception ex) { warnings.Add("托盘守护热重载通知失败：" + ex.Message); }

            SavedConfig = cfg;
            if (warnings.Count > 0)
            {
                ModernDialog.Show(this, "核心设置已保存（部分联动步骤有警告）",
                    "核心设置与 S3 配置已成功保存，但以下联动项出现异常：\n• " + string.Join("\n• ", warnings.ToArray()),
                    ModernDialogType.Warning);
            }
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
