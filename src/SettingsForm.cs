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

        Label _lblFooterMsg;
        Button _btnTest, _btnImportEnc, _btnExportEnc, _btnSave;

        readonly int _initialTab;
        public AppConfig SavedConfig { get; private set; }

        public SettingsForm(AppConfig existing) : this(existing, 0) { }

        public SettingsForm(AppConfig existing, int initialTab)
        {
            _editing = existing != null ? existing.Clone() : AppConfig.LoadUnified();
            _initialTab = initialTab;
            InitProfileDrafts();
            InitHotkeyDraft();
            InitTopMenuDraft();
            InitializeUi();
            UpdateFfmpegHint();
            UpdateWorkerFields();
            UpdateTopMenuPreview();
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
        }

        void InitializeUi()
        {
            UiTheme.ApplyFormBase(this);
            Text = "右键菜单工具箱 — 统一设置（分层配置）";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(700, 548);

            var tabs = new TabControl
            {
                Location = new Point(12, 12),
                Size = new Size(676, 454),
                Font = UiTheme.FontRegular(9.2F)
            };

            var tabModules     = new TabPage(" 🧩 模块开关 ") { BackColor = UiTheme.Bg, Padding = new Padding(8) };
            var tabTopMenu     = new TabPage(" 📌 外置右键 ") { BackColor = UiTheme.Bg, Padding = new Padding(8) };
            var tabHotkeys     = new TabPage(" ⌨ 快捷键 ") { BackColor = UiTheme.Bg, Padding = new Padding(8) };
            var tabCloud       = new TabPage(" ☁ S3存储 ") { BackColor = UiTheme.Bg, Padding = new Padding(8) };
            var tabFfNet       = new TabPage(" 🎬 FFmpeg/网络 ") { BackColor = UiTheme.Bg, Padding = new Padding(8) };
            var tabAccountSync = new TabPage(" 🔑 账号与云同步 ") { BackColor = UiTheme.Bg, Padding = new Padding(8) };

            BuildModulesTab(tabModules);
            BuildTopMenuTab(tabTopMenu);
            BuildHotkeysTab(tabHotkeys);
            BuildCloudTab(tabCloud);
            BuildFfmpegNetTab(tabFfNet);
            BuildAccountSyncTab(tabAccountSync);

            tabs.TabPages.AddRange(new[] { tabModules, tabTopMenu, tabHotkeys, tabCloud, tabFfNet, tabAccountSync });
            if (_initialTab >= 0 && _initialTab < tabs.TabPages.Count) tabs.SelectedIndex = _initialTab;

            _lblFooterMsg = new Label
            {
                Location = new Point(14, 474),
                Size = new Size(672, 20),
                Font = UiTheme.FontRegular(8.3F),
                ForeColor = UiTheme.TextSub,
                Text = "保存设置后将自动同步更新右键菜单，并热通知后台单托盘守护立即生效。"
            };

            _btnTest = UiTheme.CreateButton("🔗 测试连接", 12, 502, 114, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnTest.Click += OnTestCloudClick;

            _btnImportEnc = UiTheme.CreateButton("📥 导入 config.enc", 132, 502, 136, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnImportEnc.Click += OnImportEncClick;

            _btnExportEnc = UiTheme.CreateButton("🔐 导出 config.enc", 274, 502, 136, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnExportEnc.Click += OnExportEncClick;

            var btnCancel = UiTheme.CreateButton("取消", 490, 502, 86, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnCancel.DialogResult = DialogResult.Cancel;

            _btnSave = UiTheme.CreateButton("💾 保存并应用", 584, 502, 104, 34, UiTheme.Primary, Color.White, true);
            _btnSave.Click += OnSaveClick;

            Controls.AddRange(new Control[] { tabs, _lblFooterMsg, _btnTest, _btnImportEnc, _btnExportEnc, btnCancel, _btnSave });
        }

        void BuildModulesTab(TabPage tab)
        {
            var card1 = new Panel { Location = new Point(8, 8), Size = new Size(592, 232), BackColor = UiTheme.CardBg };
            card1.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card1.ClientRectangle, UiTheme.CardBorder, 6);

            var lblH1 = new Label { Location = new Point(14, 10), Size = new Size(560, 22), Font = UiTheme.FontBold(9.8F), ForeColor = UiTheme.Primary, Text = "右键级联菜单模块开关（保存时自动刷新 HKCU 右键菜单）" };
            _chkModFastCopy   = new CheckBox { Location = new Point(16, 38), Size = new Size(554, 24), Text = "⚡ 本地极速复制 / 移动（FastCopy 多线程引擎 + 历史撤销）", Checked = _editing.Settings.EnableFastCopy };
            _chkLocalFgWindow = new CheckBox { Location = new Point(36, 64), Size = new Size(534, 22), ForeColor = UiTheme.Teal, Text = "复制 / 移动时弹出独立紧凑进度窗（类似原版 FastCopy；取消则直接后台静默排队）", Checked = _editing.LocalUseFgWindow };
            _chkModAltare     = new CheckBox { Location = new Point(16, 90), Size = new Size(554, 24), Text = "☁ 云端对象存储分享（支持 Altare / 甲骨文云 / R2 / 通用 S3 + FFmpeg 压缩）", Checked = _editing.Settings.EnableAltare };
            _chkModUnlocker   = new CheckBox { Location = new Point(16, 116), Size = new Size(554, 24), Text = "🔓 文件占用检测与解锁（Unlocker · Restart Manager 零驱动）", Checked = _editing.Settings.EnableUnlocker };
            _chkModQuick      = new CheckBox { Location = new Point(16, 142), Size = new Size(554, 24), Text = "📋 实用快捷与整理（路径 / 哈希 / 解散文件夹 / 归档整理 / 筛最新 / 目录清单 / AI打包 / 图片混淆）", Checked = _editing.Settings.EnableQuickTools };
            _chkTopCopyPath   = new CheckBox { Location = new Point(16, 168), Size = new Size(554, 24), ForeColor = UiTheme.Primary, Text = "📌 顶层右键紧邻「右键菜单工具箱」单独显示「复制路径」（更多外置项见「📌 外置右键」页）", Checked = _editing.EnableTopCopyPath };
            _chkTopCopyPath.CheckedChanged += (s, e) => SyncTopCopyPathFromModuleTab();
            var lblNote1      = new Label { Location = new Point(16, 198), Size = new Size(560, 20), Font = UiTheme.FontRegular(8.1F), ForeColor = UiTheme.TextSub, Text = "未启用的模块会自动从右键菜单和控制中心隐藏；普通偏好与云端密钥分层隔离保存。" };
            card1.Controls.AddRange(new Control[] { lblH1, _chkModFastCopy, _chkLocalFgWindow, _chkModAltare, _chkModUnlocker, _chkModQuick, _chkTopCopyPath, lblNote1 });

            var card2 = new Panel { Location = new Point(8, 246), Size = new Size(592, 134), BackColor = UiTheme.CardBg };
            card2.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card2.ClientRectangle, UiTheme.CardBorder, 6);

            var lblH2 = new Label { Location = new Point(14, 10), Size = new Size(410, 22), Font = UiTheme.FontBold(9.8F), ForeColor = UiTheme.Teal, Text = "单托盘守护、剪贴板自动断环与旧版清理" };
            var btnCleanLegacy = UiTheme.CreateButton("🧹 卸载旧版 FastCopy", 428, 7, 152, 26, UiTheme.WarningSoft, UiTheme.Warning, true);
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
            var card = new Panel { Location = new Point(8, 8), Size = new Size(592, 372), BackColor = UiTheme.CardBg };
            card.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card.ClientRectangle, UiTheme.CardBorder, 6);

            var lblH = new Label
            {
                Location = new Point(14, 10),
                Size = new Size(564, 22),
                Font = UiTheme.FontBold(9.6F),
                ForeColor = UiTheme.Primary,
                Text = "📌 自定义外置顶层右键菜单（勾选的功能将紧邻排在「右键菜单工具箱 >」正下方）"
            };

            _lvTopMenu = new DoubleBufferedListView
            {
                Location = new Point(14, 38),
                Size = new Size(456, 228),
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
            _lvTopMenu.Columns.Add("内置功能", 136, HorizontalAlignment.Left);
            _lvTopMenu.Columns.Add("外置显示文案", 128, HorizontalAlignment.Left);
            _lvTopMenu.Columns.Add("适用位置", 114, HorizontalAlignment.Left);
            _lvTopMenu.ItemChecked += OnTopMenuItemChecked;
            _lvTopMenu.DoubleClick += (s, e) => OnRenameTopMenuClick();

            var btnUp = UiTheme.CreateButton("▲ 上移", 480, 38, 98, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnUp.Click += (s, e) => MoveTopMenuItem(-1);

            var btnDown = UiTheme.CreateButton("▼ 下移", 480, 74, 98, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnDown.Click += (s, e) => MoveTopMenuItem(1);

            var btnRename = UiTheme.CreateButton("✏ 改显示名", 480, 118, 98, 30, UiTheme.PrimarySoft, UiTheme.Primary, true);
            btnRename.Click += (s, e) => OnRenameTopMenuClick();

            var btnReset = UiTheme.CreateButton("↺ 恢复默认", 480, 236, 98, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnReset.Click += (s, e) =>
            {
                _topMenuDraft.Clear();
                foreach (var def in TopMenuCatalog.All)
                    _topMenuDraft.Add(new TopMenuEntry { Id = def.Id, Enabled = (def.Id == "copypath") });
                RefreshTopMenuList();
            };

            var lblPrevTitle = new Label
            {
                Location = new Point(14, 274),
                Size = new Size(190, 18),
                Font = UiTheme.FontBold(8.4F),
                ForeColor = UiTheme.TextSub,
                Text = "右键菜单效果预览（紧邻排列）："
            };
            _lblTopMenuPreview = new Label
            {
                Location = new Point(14, 294),
                Size = new Size(564, 68),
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
            var card = new Panel { Location = new Point(8, 8), Size = new Size(576, 372), BackColor = UiTheme.CardBg };
            card.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card.ClientRectangle, UiTheme.CardBorder, 6);

            var lblH = new Label { Location = new Point(14, 10), Size = new Size(548, 20), Font = UiTheme.FontBold(9.5F), ForeColor = UiTheme.Primary, Text = "⌨ 全局快捷键配置（支持 F1~F12 单键如 F10，或 Ctrl / Alt / Shift 组合键）" };
            card.Controls.Add(lblH);

            string[] keys   = { "open_center", "copy", "cut", "paste", "undo", "unlock", "shred" };
            string[] labels = {
                "🧰 一键打开工具箱控制中心:",
                "⚡ 极速复制（记录选中项）:",
                "⚡ 极速剪切（记录选中项）:",
                "⚡ 极速粘贴（入本地泳道）:",
                "↩ 撤销上次复制 / 移动:",
                "🔓 一键解除占用（静默直通）:",
                "💥 一键解锁并粉碎（带确认）:"
            };

            for (int i = 0; i < keys.Length; i++)
            {
                int y = 38 + i * 34;
                string k = keys[i];
                Color col = i == 0 ? UiTheme.Primary : (i >= 5 ? UiTheme.Danger : UiTheme.TextMain);
                var lbl = new Label { Location = new Point(16, y + 3), Size = new Size(206, 20), Text = labels[i], ForeColor = col, Font = (i == 0 ? UiTheme.FontBold(8.8F) : UiTheme.FontRegular(8.8F)) };
                var tb = new TextBox { Location = new Point(226, y), Size = new Size(232, 23), ReadOnly = true, Tag = k, Text = _hkDraft[k].Display(), BackColor = Color.FromArgb(249, 250, 252) };
                tb.GotFocus += (s, e) => { ((TextBox)s).Text = "请按下 F1~F12 或组合键…"; };
                tb.LostFocus += (s, e) => { var b = (TextBox)s; b.Text = _hkDraft[(string)b.Tag].Display(); };
                tb.KeyDown += OnHotkeyKeyDown;

                var btnClr = UiTheme.CreateButton("清除", 466, y - 1, 88, 25, UiTheme.BtnNeutral, UiTheme.TextMain, false);
                btnClr.Click += (s, e) => { _hkDraft[k] = HotkeyBinding.Make(0, 0); _hkBoxes[k].Text = _hkDraft[k].Display(); };

                _hkBoxes[k] = tb;
                card.Controls.AddRange(new Control[] { lbl, tb, btnClr });
            }

            _chkExplorerCtrlTakeover = new CheckBox
            {
                Location = new Point(16, 282),
                Size = new Size(548, 22),
                Font = UiTheme.FontBold(8.6F),
                ForeColor = UiTheme.Teal,
                Checked = _editing.Settings.EnableExplorerCtrlTakeover,
                Text = "⚡ 智能接管资源管理器原生 Ctrl+C/X/V/Z/Y（仅文件列表生效，重命名/其他软件 100% 放行）"
            };

            var btnReset = UiTheme.CreateButton("恢复默认快捷键", 16, 316, 138, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnReset.Click += (s, e) =>
            {
                _hkDraft["open_center"] = HotkeyBinding.Make(0, 121); // F10
                _hkDraft["copy"]   = HotkeyBinding.Make(1, (uint)'C');
                _hkDraft["cut"]    = HotkeyBinding.Make(1, (uint)'X');
                _hkDraft["paste"]  = HotkeyBinding.Make(1, (uint)'V');
                _hkDraft["undo"]   = HotkeyBinding.Make(0, 0);
                _hkDraft["unlock"] = HotkeyBinding.Make(1, (uint)'U');
                _hkDraft["shred"]  = HotkeyBinding.Make(5, (uint)'D');
                foreach (var kv in _hkBoxes) kv.Value.Text = _hkDraft[kv.Key].Display();
            };

            var lblTip = new Label
            {
                Location = new Point(166, 314),
                Size = new Size(394, 38),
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
            var card = new Panel { Location = new Point(8, 8), Size = new Size(592, 372), BackColor = UiTheme.CardBg };
            card.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card.ClientRectangle, UiTheme.CardBorder, 6);

            var lblH = new Label { Location = new Point(14, 10), Size = new Size(560, 22), Font = UiTheme.FontBold(9.8F), ForeColor = UiTheme.Primary, Text = "☁ 通用 S3 对象存储凭证（支持 Altare U3 / 甲骨文云 / R2 / AWS / MinIO）" };

            var lblPro = new Label { Location = new Point(14, 38), Size = new Size(116, 22), Text = "云服务商预设:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboProvider = new ComboBox { Location = new Point(134, 36), Size = new Size(440, 24), DropDownStyle = ComboBoxStyle.DropDownList };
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

            AddRow(card, "桶名 (Bucket):", 68, out _txtBucket, _editing.Bucket);
            AddRow(card, "Access Key ID:", 98, out _txtAccessKey, _editing.AccessKey);

            var lblSk = new Label { Location = new Point(14, 130), Size = new Size(116, 22), Text = "Secret Key:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtSecretKey = new TextBox { Location = new Point(134, 128), Size = new Size(368, 24), UseSystemPasswordChar = true, Text = _editing.SecretKey ?? "" };
            _chkShowSecret = new CheckBox { Location = new Point(510, 130), Size = new Size(66, 20), Text = "显示", ForeColor = UiTheme.TextSub };
            _chkShowSecret.CheckedChanged += (s, e) => _txtSecretKey.UseSystemPasswordChar = !_chkShowSecret.Checked;
            card.Controls.AddRange(new Control[] { lblSk, _txtSecretKey, _chkShowSecret });

            AddRow(card, "Endpoint 地址:", 158, out _txtEndpoint, _editing.Endpoint);

            var lblReg = new Label { Location = new Point(14, 190), Size = new Size(116, 22), Text = "Region:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtRegion = new TextBox { Location = new Point(134, 188), Size = new Size(110, 24), Text = _editing.Region ?? "auto" };

            var lblQuota = new Label { Location = new Point(252, 190), Size = new Size(88, 22), Text = "配额(GB,0无):", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _numQuotaGb = new NumericUpDown { Location = new Point(342, 188), Size = new Size(64, 24), Minimum = 0, Maximum = 100000, DecimalPlaces = 0, Value = Math.Max(0, Math.Min(100000, (decimal)_editing.CloudQuotaGb)) };

            var lblDays = new Label { Location = new Point(414, 190), Size = new Size(64, 22), Text = "默认保留:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboDefaultDays = new ComboBox { Location = new Point(478, 188), Size = new Size(96, 24), DropDownStyle = ComboBoxStyle.DropDownList };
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
                Location = new Point(134, 218),
                Size = new Size(440, 22),
                ForeColor = UiTheme.TextMain,
                Text = "使用 Path-Style 寻址（Altare / 甲骨文云 / R2 / MinIO 勾选；AWS / OSS 取消）",
                Checked = _editing.CloudPathStyle
            };

            var lblMode = new Label { Location = new Point(14, 248), Size = new Size(116, 22), Text = "分享链接样式:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboShortMode = new ComboBox { Location = new Point(134, 246), Size = new Size(440, 24), DropDownStyle = ComboBoxStyle.DropDownList };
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

            var lblW = new Label { Location = new Point(14, 278), Size = new Size(116, 22), Text = "Worker 域名:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtWorkerUrl = new TextBox { Location = new Point(134, 276), Size = new Size(298, 24), Text = _editing.WorkerBaseUrl ?? "" };
            _chkWorkerRaw = new CheckBox { Location = new Point(440, 278), Size = new Size(134, 20), Text = "直出流 (/raw/)", ForeColor = UiTheme.TextSub, Checked = _editing.WorkerRawMode };

            _lblProviderTip = new Label
            {
                Location = new Point(14, 308),
                Size = new Size(562, 54),
                Font = UiTheme.FontRegular(8.0F),
                ForeColor = UiTheme.TextSub,
                Text = CloudProviders.Presets[proIdx].Tip + "\n密钥保存：" + AppPaths.GetPreferredSecretPath()
            };

            card.Controls.AddRange(new Control[]
            {
                lblH, lblPro, _cboProvider, lblReg, _txtRegion, lblQuota, _numQuotaGb, lblDays, _cboDefaultDays,
                _chkPathStyle, lblMode, _cboShortMode, lblW, _txtWorkerUrl, _chkWorkerRaw, _lblProviderTip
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
            var cardFf = new Panel { Location = new Point(8, 8), Size = new Size(636, 178), BackColor = UiTheme.CardBg };
            cardFf.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, cardFf.ClientRectangle, UiTheme.CardBorder, 6);

            var lblH = new Label { Location = new Point(14, 10), Size = new Size(600, 22), Font = UiTheme.FontBold(9.8F), ForeColor = UiTheme.Purple, Text = "🎬 FFmpeg 视频压缩配置" };
            var lblP = new Label { Location = new Point(14, 42), Size = new Size(116, 22), Text = "ffmpeg.exe 路径:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtFfmpegPath = new TextBox { Location = new Point(134, 40), Size = new Size(280, 24), Text = _editing.FfmpegPath ?? "" };
            _txtFfmpegPath.TextChanged += (s, e) => UpdateFfmpegHint();

            var btnBrowse = UiTheme.CreateButton("浏览...", 420, 39, 64, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnBrowse.Click += (s, e) =>
            {
                using (var ofd = new OpenFileDialog { Title = "选择 ffmpeg.exe", Filter = "ffmpeg.exe|ffmpeg.exe|*.exe|*.exe" })
                    if (ofd.ShowDialog(this) == DialogResult.OK) _txtFfmpegPath.Text = ofd.FileName;
            };
            var btnAuto = UiTheme.CreateButton("自动找", 490, 39, 64, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnAuto.Click += (s, e) =>
            {
                string f = FfmpegCompressor.FindFfmpeg("");
                if (!string.IsNullOrEmpty(f)) { _txtFfmpegPath.Text = f; UpdateFfmpegHint(); }
                else ModernDialog.Show(this, "未找到 FFmpeg", "未在常见路径找到 ffmpeg.exe，可运行：\nwinget install Gyan.FFmpeg", ModernDialogType.Info, "winget install Gyan.FFmpeg");
            };

            _lblFfmpegState = new Label { Location = new Point(134, 68), Size = new Size(420, 18), Font = UiTheme.FontRegular(8.1F) };
            _chkFfmpegDefault = new CheckBox { Location = new Point(14, 98), Size = new Size(230, 22), Text = "默认勾选「FFmpeg 压缩后上传」", Checked = _editing.FfmpegDefaultEnabled };
            var lblPre = new Label { Location = new Point(252, 100), Size = new Size(68, 20), Text = "默认预设:", ForeColor = UiTheme.TextSub };
            _cboFfmpegPreset = new ComboBox { Location = new Point(324, 97), Size = new Size(230, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            int ps = 0;
            for (int i = 0; i < FfmpegCompressor.Presets.Length; i++)
            {
                _cboFfmpegPreset.Items.Add(FfmpegCompressor.Presets[i].Name);
                if (string.Equals(FfmpegCompressor.Presets[i].Id, _editing.FfmpegPreset, StringComparison.OrdinalIgnoreCase)) ps = i;
            }
            _cboFfmpegPreset.SelectedIndex = ps;

            var lnkWinget = new LinkLabel { Location = new Point(14, 140), Size = new Size(540, 20), Font = UiTheme.FontRegular(8.2F), Text = "没有 FFmpeg？点击复制一键安装命令：winget install Gyan.FFmpeg" };
            lnkWinget.LinkClicked += (s, e) => { if (UiTheme.CopyTextSafe("winget install Gyan.FFmpeg")) lnkWinget.Text = "✔ 已复制命令：winget install Gyan.FFmpeg"; };

            cardFf.Controls.AddRange(new Control[] { lblH, lblP, _txtFfmpegPath, btnBrowse, btnAuto, _lblFfmpegState, _chkFfmpegDefault, lblPre, _cboFfmpegPreset, lnkWinget });

            var cardNet = new Panel { Location = new Point(8, 194), Size = new Size(636, 118), BackColor = UiTheme.CardBg };
            cardNet.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, cardNet.ClientRectangle, UiTheme.CardBorder, 6);

            var lblNH = new Label { Location = new Point(14, 10), Size = new Size(600, 22), Font = UiTheme.FontBold(9.8F), ForeColor = UiTheme.Success, Text = "🌐 云端上传网络与并发设置" };
            _chkBypassProxy = new CheckBox { Location = new Point(16, 40), Size = new Size(600, 24), Text = "强制直连云端 S3（忽略 Windows 系统代理，适合对比直连与代理速度）", Checked = _editing.BypassSystemProxy };
            var lblPar = new Label { Location = new Point(16, 74), Size = new Size(106, 22), Text = "分片并发线程数:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboParallel = new ComboBox { Location = new Point(126, 72), Size = new Size(180, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboParallel.Items.AddRange(new object[] { "4 线程（均衡）", "6 线程（跨境加速）", "8 线程（高并发）" });
            if (_editing.ParallelParts >= 8) _cboParallel.SelectedIndex = 2;
            else if (_editing.ParallelParts >= 6) _cboParallel.SelectedIndex = 1;
            else _cboParallel.SelectedIndex = 0;

            cardNet.Controls.AddRange(new Control[] { lblNH, _chkBypassProxy, lblPar, _cboParallel });

            var cardUpd = new Panel { Location = new Point(8, 320), Size = new Size(636, 86), BackColor = UiTheme.CardBg };
            cardUpd.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, cardUpd.ClientRectangle, UiTheme.CardBorder, 6);
            var lblUH = new Label
            {
                Location = new Point(14, 10), Size = new Size(460, 22),
                Font = UiTheme.FontBold(9.8F), ForeColor = UiTheme.Primary,
                Text = string.Format("🔄 软件版本与 GitHub 自动更新（当前 v{0}）", AppVersionInfo.Version)
            };
            var btnCheckNow = UiTheme.CreateButton("🔄 立即检查更新", 494, 8, 126, 28, UiTheme.PrimarySoft, UiTheme.Primary, true);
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
                Location = new Point(16, 44), Size = new Size(600, 24),
                Text = string.Format("启动控制中心时每日静默检查 {0}/{1} 新版本（校验 SHA-256，保留全部配置）",
                    AppVersionInfo.RepoOwner, AppVersionInfo.RepoName),
                Checked = !_editing.Settings.AutoCheckUpdates.HasValue || _editing.Settings.AutoCheckUpdates.Value
            };
            cardUpd.Controls.AddRange(new Control[] { lblUH, btnCheckNow, _chkAutoUpdate });
            tab.Controls.AddRange(new Control[] { cardFf, cardNet, cardUpd });
        }

        void AddRow(Panel parent, string label, int y, out TextBox txt, string val)
        {
            var lbl = new Label { Location = new Point(14, y + 2), Size = new Size(116, 22), Text = label, ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            txt = new TextBox { Location = new Point(134, y), Size = new Size(440, 24), Text = val ?? "" };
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
            cfg.Normalize();
            return cfg;
        }

        void OnTestCloudClick(object sender, EventArgs e)
        {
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
            _cloudSync = new CloudSyncControl(() => CollectConfig(), ReloadAfterCloudRestore, false)
            {
                Dock = DockStyle.Fill
            };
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
            _lblProviderTip.Text = CloudProviders.Presets[proIdx].Tip + "\n密钥保存：" + AppPaths.GetPreferredSecretPath();
            _lblFooterMsg.ForeColor = UiTheme.Success;
            _lblFooterMsg.Text = "✔ 已从云端加密备份恢复全部配置与密钥，并刷新本设置窗口。";
        }

        void OnSaveClick(object sender, EventArgs e)
        {
            if (_cloudSync != null) _cloudSync.SaveInputs();
            var cfg = CollectConfig();
            try
            {
                cfg.SaveAll();
                // 实时刷新 HKCU 右键菜单
                RegistryMenuManager.ApplyMenus(cfg.Settings, Application.ExecutablePath);
                // 同步热通知托盘守护重载配置与热键，避免独立 --settings 进程退出时截断发送
                if (DaemonClient.IsDaemonRunning())
                    DaemonClient.SendCommand(new DaemonCommand { Action = "reload_config" }, false);
                SavedConfig = cfg;
                DialogResult = DialogResult.OK;
                Close();
            }
            catch (Exception ex)
            {
                ModernDialog.Show(this, "保存失败", ex.Message, ModernDialogType.Error);
            }
        }
    }
}
