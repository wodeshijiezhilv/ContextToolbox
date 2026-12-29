// LargeFileTransferForm.cs
// 右键菜单工具箱 —「📦 大文件分包与设备直传」窗口（纯二进制极速切片 / 云端分包直传 / IDM & 内置多线程 Range 下载自动合并）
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
        readonly AppConfig _appCfg;
        readonly string _initialFile;
        readonly int _initialTab;
        DeviceTransferConfig _devCfg;
        CancellationTokenSource _cts;

        // Tab 0: 本地切片与合并
        TextBox _txtSplitSrc, _txtSplitOut;
        RadioButton _radByCount, _radBySize;
        NumericUpDown _numParts, _numChunkMb;
        CheckBox _chkMergeTail;
        Label _lblSplitPreview, _lblSplitStatus;
        SmoothProgressBar _barSplit;
        Button _btnStartSplit, _btnCancelSplit, _btnLocalMerge;

        // Tab 1: A 机云端分包上传
        TextBox _txtSendSrc, _txtSendManifestOut;
        ComboBox _cboSendChannel, _cboSendDays, _cboSendMode;
        NumericUpDown _numSendVal;
        CheckBox _chkSendMergeTail, _chkSendCleanStage;
        Label _lblSendStatus;
        SmoothProgressBar _barSend;
        Button _btnSendStart, _btnSendCancel, _btnCopyManifest;

        // Tab 2: B 机接收下载与自动合并
        TextBox _txtRecvDir, _txtManifestInput;
        ComboBox _cboRecvThreads;
        CheckBox _chkDelAfterMerge;
        DoubleBufferedListView _lvRecvChunks;
        Label _lblRecvInfo, _lblRecvStatus;
        SmoothProgressBar _barRecv;
        Button _btnIdmDl, _btnBuiltinDl, _btnMergeNow, _btnRecvCancel;
        TransferManifestDto _loadedManifest;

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
            Text = "📦 大文件分包切片与设备直传（Telegram 大包 · OneDrive / S3 / Google Drive · IDM / 多线程合并）";
            ClientSize = new Size(760, 560);
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(700, 520);
            AllowDrop = true;
            DragEnter += (s, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            DragDrop += OnFormDrop;
            FormClosing += (s, e) => CancelRunning();

            var tabs = new TabControl
            {
                Location = new Point(12, 12),
                Size = new Size(736, 536),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(9.2F)
            };

            var tabSplit = new TabPage(" 🔪 极速切片 / Telegram 大包 ") { BackColor = UiTheme.Bg, Padding = new Padding(8) };
            var tabSend  = new TabPage(" 📤 云端分包直传（A机发送） ") { BackColor = UiTheme.Bg, Padding = new Padding(8) };
            var tabRecv  = new TabPage(" 📥 IDM / 多线程接收合并（B机） ") { BackColor = UiTheme.Bg, Padding = new Padding(8) };

            BuildSplitTab(tabSplit);
            BuildSendTab(tabSend);
            BuildRecvTab(tabRecv);

            tabs.TabPages.AddRange(new[] { tabSplit, tabSend, tabRecv });
            if (_initialTab >= 0 && _initialTab < tabs.TabPages.Count) tabs.SelectedIndex = _initialTab;
            Controls.Add(tabs);

            if (!string.IsNullOrEmpty(_initialFile) && File.Exists(_initialFile))
            {
                if (_initialFile.EndsWith(".tbmanifest.json", StringComparison.OrdinalIgnoreCase))
                {
                    tabs.SelectedIndex = 2;
                    TryLoadManifestFile(_initialFile);
                }
                else
                {
                    _txtSplitSrc.Text = _initialFile;
                    _txtSplitOut.Text = Path.GetDirectoryName(_initialFile) ?? "";
                    _txtSendSrc.Text = _initialFile;
                    UpdateSplitPreview();
                }
            }
        }

        void OnFormDrop(object sender, DragEventArgs e)
        {
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0 || !File.Exists(files[0])) return;
            string f = files[0];
            if (f.EndsWith(".tbmanifest.json", StringComparison.OrdinalIgnoreCase))
                TryLoadManifestFile(f);
            else
            {
                _txtSplitSrc.Text = f;
                _txtSplitOut.Text = Path.GetDirectoryName(f) ?? "";
                _txtSendSrc.Text = f;
                UpdateSplitPreview();
            }
        }

        void CancelRunning()
        {
            if (_cts != null) { try { _cts.Cancel(); } catch { } }
        }

        // =====================================================================
        // Tab 1: 本地零压缩极速切片 / 合并
        // =====================================================================
        void BuildSplitTab(TabPage page)
        {
            var card = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.CardBg, Padding = new Padding(14) };
            card.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card.ClientRectangle, UiTheme.CardBorder, 6);

            var lblH = new Label
            {
                Location = new Point(16, 14), Size = new Size(670, 24),
                Font = UiTheme.FontBold(10.2F), ForeColor = UiTheme.Primary,
                Text = "🔪 零压缩二进制流切片器（6GB 秒级切 10 份 · 兼作 Telegram 2GB/600MB 上传分包工具）"
            };

            var l1 = new Label { Location = new Point(16, 52), Size = new Size(88, 22), Text = "源文件:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtSplitSrc = new TextBox { Location = new Point(108, 50), Size = new Size(504, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            _txtSplitSrc.TextChanged += (s, e) => UpdateSplitPreview();
            var bPickSrc = UiTheme.CreateButton("选择文件...", 618, 49, 80, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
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
            _txtSplitOut = new TextBox { Location = new Point(108, 84), Size = new Size(504, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            var bPickOut = UiTheme.CreateButton("浏览...", 618, 83, 80, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            bPickOut.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            bPickOut.Click += (s, e) => { string d = FolderPicker.PickFolder("选择分卷输出文件夹"); if (!string.IsNullOrEmpty(d)) _txtSplitOut.Text = d; };

            var modeBox = new Panel { Location = new Point(16, 122), Size = new Size(682, 114), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, BackColor = Color.FromArgb(248, 250, 252) };
            modeBox.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, modeBox.ClientRectangle, UiTheme.CardBorder, 5);

            _radByCount = new RadioButton { Location = new Point(14, 14), Size = new Size(190, 24), Checked = _devCfg.SplitMode != "size", Text = "模式 A · 严格均分总份数：" };
            _numParts = new NumericUpDown { Location = new Point(210, 14), Size = new Size(74, 24), Minimum = 2, Maximum = 200, Value = _devCfg.SplitParts };
            var lblPartsU = new Label { Location = new Point(290, 16), Size = new Size(260, 22), Text = "份（例如 6GB ÷ 10 → 10 个约 615MB 分包）", ForeColor = UiTheme.TextSub };

            _radBySize = new RadioButton { Location = new Point(14, 48), Size = new Size(190, 24), Checked = _devCfg.SplitMode == "size", Text = "模式 B · 按单包上限大小：" };
            _numChunkMb = new NumericUpDown { Location = new Point(210, 48), Size = new Size(74, 24), Minimum = 1, Maximum = 4096, Value = _devCfg.MaxChunkMb };
            var lblMbU = new Label { Location = new Point(290, 50), Size = new Size(200, 22), Text = "MB / 包（适配 600MB / 1900MB 限制）", ForeColor = UiTheme.TextSub };

            _chkMergeTail = new CheckBox
            {
                Location = new Point(32, 80), Size = new Size(600, 24), Checked = _devCfg.MergeSmallTail,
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
                Location = new Point(16, 248), Size = new Size(682, 42), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.8F), ForeColor = UiTheme.Teal, BackColor = UiTheme.SuccessSoft,
                Padding = new Padding(10, 6, 10, 6), Text = "请选择或拖入任意大文件，实时预估分卷数量与每卷大小..."
            };

            _barSplit = new SmoothProgressBar { Location = new Point(16, 306), Size = new Size(682, 16), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            _lblSplitStatus = new Label { Location = new Point(16, 330), Size = new Size(682, 22), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, ForeColor = UiTheme.TextSub, Text = "就绪（不压缩，直接按磁盘顺序流复制并生成 .tbmanifest.json 校验清单）" };

            _btnStartSplit = UiTheme.CreateButton("🔪 开始极速切片", 16, 366, 164, 36, UiTheme.Primary, Color.White, true);
            _btnStartSplit.Click += OnStartLocalSplitClick;

            _btnCancelSplit = UiTheme.CreateButton("停止", 190, 366, 76, 36, UiTheme.DangerSoft, UiTheme.Danger, false);
            _btnCancelSplit.Enabled = false;
            _btnCancelSplit.Click += (s, e) => CancelRunning();

            _btnLocalMerge = UiTheme.CreateButton("🔀 从 .tbmanifest.json 合并校验还原...", 430, 366, 268, 36, UiTheme.SuccessSoft, UiTheme.Success, true);
            _btnLocalMerge.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnLocalMerge.Click += OnManualMergeManifestClick;

            card.Controls.AddRange(new Control[] { lblH, l1, _txtSplitSrc, bPickSrc, l2, _txtSplitOut, bPickOut, modeBox, _lblSplitPreview, _barSplit, _lblSplitStatus, _btnStartSplit, _btnCancelSplit, _btnLocalMerge });
            page.Controls.Add(card);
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
                TryLoadManifestFile(ofd.FileName);
                string partsDir = Path.GetDirectoryName(ofd.FileName);
                string outDir = FolderPicker.PickFolder("选择合并还原文件的保存目录") ?? partsDir;
                RunMergeInBackground(_loadedManifest, partsDir, outDir, false);
            }
        }

        // =====================================================================
        // Tab 2: A 机云端分包直传
        // =====================================================================
        void BuildSendTab(TabPage page)
        {
            var card = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.CardBg, Padding = new Padding(14) };
            card.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card.ClientRectangle, UiTheme.CardBorder, 6);

            var lblH = new Label { Location = new Point(16, 14), Size = new Size(680, 24), Font = UiTheme.FontBold(10.2F), ForeColor = UiTheme.Primary, Text = "📤 分包云端直传（上传分卷 + 自动生成可给 B 机 IDM/多线程拉取的 .tbmanifest.json 清单）" };

            var lSrc = new Label { Location = new Point(16, 50), Size = new Size(88, 22), Text = "待发文件:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtSendSrc = new TextBox { Location = new Point(108, 48), Size = new Size(504, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            var bPick = UiTheme.CreateButton("选择文件...", 618, 47, 80, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            bPick.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            bPick.Click += (s, e) => { using (var ofd = new OpenFileDialog { Title = "选择要分包发送的文件" }) if (ofd.ShowDialog(this) == DialogResult.OK) _txtSendSrc.Text = ofd.FileName; };

            var lCh = new Label { Location = new Point(16, 84), Size = new Size(88, 22), Text = "直传通道:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboSendChannel = new ComboBox { Location = new Point(108, 82), Size = new Size(390, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboSendChannel.Items.AddRange(new object[]
            {
                "OneDrive API (AppFolder · 免翻墙 · 直链喂 IDM)",
                "S3 对象存储 (R2 / 甲骨文 / Altare · 预签名喂 IDM)",
                "Google Drive API (Resumable · 走代理+内置多线程)",
                "OneDrive 本地同步收件箱 (直拷进本地同步目录)"
            });
            string dc = (_devCfg.DefaultChannel ?? "onedrive").ToLowerInvariant();
            _cboSendChannel.SelectedIndex = dc == "s3" ? 1 : (dc == "gdrive" ? 2 : (dc == "onedrive_local" ? 3 : 0));

            var lDays = new Label { Location = new Point(510, 84), Size = new Size(76, 22), Text = "S3保留天数:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboSendDays = new ComboBox { Location = new Point(590, 82), Size = new Size(108, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboSendDays.Items.AddRange(new object[] { "1 天", "3 天", "7 天", "30 天" });
            _cboSendDays.SelectedIndex = 2;

            var lMode = new Label { Location = new Point(16, 118), Size = new Size(88, 22), Text = "切片策略:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboSendMode = new ComboBox { Location = new Point(108, 116), Size = new Size(190, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboSendMode.Items.AddRange(new object[] { "按固定份数均分 (默认 10 份)", "按单包上限 MB 切片" });
            _cboSendMode.SelectedIndex = _devCfg.SplitMode == "size" ? 1 : 0;
            _numSendVal = new NumericUpDown { Location = new Point(306, 116), Size = new Size(76, 24), Minimum = 1, Maximum = 4096, Value = _devCfg.SplitMode == "size" ? _devCfg.MaxChunkMb : _devCfg.SplitParts };
            _cboSendMode.SelectedIndexChanged += (s, e) => { _numSendVal.Value = _cboSendMode.SelectedIndex == 1 ? _devCfg.MaxChunkMb : _devCfg.SplitParts; };
            _chkSendMergeTail = new CheckBox { Location = new Point(394, 117), Size = new Size(156, 22), Checked = _devCfg.MergeSmallTail, Text = "小尾包(<35%)自动并包" };
            _chkSendCleanStage = new CheckBox { Location = new Point(556, 117), Size = new Size(150, 22), Checked = true, Text = "传完自动清本地切片" };

            var lOut = new Label { Location = new Point(16, 152), Size = new Size(88, 22), Text = "清单 JSON:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtSendManifestOut = new TextBox
            {
                Location = new Point(16, 178), Size = new Size(682, 162), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 8.4F), BackColor = Color.White
            };

            _barSend = new SmoothProgressBar { Location = new Point(16, 352), Size = new Size(682, 16), Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
            _lblSendStatus = new Label { Location = new Point(16, 374), Size = new Size(682, 22), Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right, ForeColor = UiTheme.TextSub, Text = "提示：每上传完一个分包即写入直链与 SHA-256；发送完成后复制清单给 B 机即可极速拉取合并。" };

            _btnSendStart = UiTheme.CreateButton("🚀 切片并云端分包上传", 16, 408, 196, 36, UiTheme.Primary, Color.White, true);
            _btnSendStart.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnSendStart.Click += OnSendUploadClick;

            _btnSendCancel = UiTheme.CreateButton("中止", 220, 408, 72, 36, UiTheme.DangerSoft, UiTheme.Danger, false);
            _btnSendCancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnSendCancel.Enabled = false;
            _btnSendCancel.Click += (s, e) => CancelRunning();

            _btnCopyManifest = UiTheme.CreateButton("📋 复制清单 JSON 给 B 机", 502, 408, 196, 36, UiTheme.Success, Color.White, true);
            _btnCopyManifest.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            _btnCopyManifest.Click += (s, e) =>
            {
                if (!string.IsNullOrEmpty(_txtSendManifestOut.Text) && UiTheme.CopyTextSafe(_txtSendManifestOut.Text))
                    _lblSendStatus.Text = "✔ 已复制 .tbmanifest.json 清单到剪贴板，发给 B 机粘贴即可下载合并！";
            };

            card.Controls.AddRange(new Control[] { lblH, lSrc, _txtSendSrc, bPick, lCh, _cboSendChannel, lDays, _cboSendDays, lMode, _cboSendMode, _numSendVal, _chkSendMergeTail, _chkSendCleanStage, lOut, _txtSendManifestOut, _barSend, _lblSendStatus, _btnSendStart, _btnSendCancel, _btnCopyManifest });
            page.Controls.Add(card);
        }

        string SelectedSendChannelKey()
        {
            switch (_cboSendChannel.SelectedIndex)
            {
                case 1: return "s3";
                case 2: return "gdrive";
                case 3: return "onedrive_local";
                default: return "onedrive";
            }
        }

        void OnSendUploadClick(object sender, EventArgs e)
        {
            string src = (_txtSendSrc.Text ?? "").Trim().Trim('"');
            if (string.IsNullOrEmpty(src) || !File.Exists(src)) { ModernDialog.Show(this, "提示", "请先选择有效待发文件。", ModernDialogType.Warning); return; }

            string ch = SelectedSendChannelKey();
            int[] dayVals = { 1, 3, 7, 30 };
            int days = dayVals[Math.Max(0, Math.Min(3, _cboSendDays.SelectedIndex))];
            bool byCount = _cboSendMode.SelectedIndex == 0;
            int val = (int)_numSendVal.Value;
            bool mergeTail = _chkSendMergeTail.Checked;
            bool cleanStage = _chkSendCleanStage.Checked;

            _devCfg.DefaultChannel = ch;
            _devCfg.Save();

            CancelRunning();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            var hubCfg = ProxyHubConfig.Load();
            _btnSendStart.Enabled = false;
            _btnSendCancel.Enabled = true;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                string stageDir = Path.Combine(Path.GetTempPath(), "ctb_send_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                try
                {
                    SafeUi(() => _lblSendStatus.Text = "第 1 阶段：正在流式切片并计算分卷 SHA-256...");
                    var mf = ChunkStreamEngine.SplitFile(src, stageDir, byCount, val, (long)val * 1024L * 1024L, mergeTail, ct, (d, tot, msg) =>
                    {
                        SafeUi(() => { _barSend.Value = tot > 0 ? (int)Math.Min(30, d * 30 / tot) : 30; _lblSendStatus.Text = msg; });
                    });
                    mf.Channel = ch;

                    long totalBytes = Math.Max(1, mf.TotalBytes);
                    long uploadedDone = 0;
                    for (int i = 0; i < mf.Chunks.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var c = mf.Chunks[i];
                        string lp = Path.Combine(stageDir, c.PartName);
                        string url, fid, s3k;
                        int idx = i;
                        CloudChunkTransferEngine.UploadPartStreaming(ch, _appCfg, hubCfg, _devCfg, lp, mf.TransferId, days, ct, (sent, ptot) =>
                        {
                            long overall = uploadedDone + sent;
                            int pct = 30 + (int)Math.Min(68, overall * 68 / totalBytes);
                            SafeUi(() => { _barSend.Value = pct; _lblSendStatus.Text = string.Format("正在上传第 {0}/{1} 卷：{2} ({3}/{4})", idx + 1, mf.Chunks.Count, c.PartName, FormatUtil.FormatBytes(sent), FormatUtil.FormatBytes(ptot)); });
                        }, out url, out fid, out s3k);
                        c.DownloadUrl = url;
                        c.FileId = fid;
                        c.S3Key = s3k;
                        uploadedDone += c.Size;
                    }

                    string mfJson = ChunkStreamEngine.SerializeManifest(mf);
                    string outMfPath = Path.Combine(Path.GetDirectoryName(src) ?? stageDir, mf.FileName + ".tbmanifest.json");
                    ChunkStreamEngine.SaveManifest(mf, outMfPath);

                    if (ch == "onedrive_local" && !string.IsNullOrEmpty(_devCfg.OneDriveInboxDir))
                    {
                        string odMf = Path.Combine(_devCfg.OneDriveInboxDir, mf.TransferId, mf.FileName + ".tbmanifest.json");
                        ChunkStreamEngine.SaveManifest(mf, odMf);
                    }

                    if (cleanStage) { try { Directory.Delete(stageDir, true); } catch { } }

                    SafeUi(() =>
                    {
                        _btnSendStart.Enabled = true;
                        _btnSendCancel.Enabled = false;
                        _barSend.Value = 100;
                        _txtSendManifestOut.Text = mfJson;
                        UiTheme.CopyTextSafe(mfJson);
                        _lblSendStatus.Text = "✔ 上传完成！清单已保存至 " + outMfPath + " 且已复制到剪贴板。";
                        ModernDialog.Show(this, "分包直传上传完成", "全部 " + mf.Chunks.Count + " 个分包已上传完毕！\n清单已复制到剪贴板，发送给 B 机在「接收合并」页粘贴即可极速下载合并。", ModernDialogType.Success);
                    });
                }
                catch (Exception ex)
                {
                    if (cleanStage) { try { Directory.Delete(stageDir, true); } catch { } }
                    SafeUi(() =>
                    {
                        _btnSendStart.Enabled = true;
                        _btnSendCancel.Enabled = false;
                        _lblSendStatus.Text = "❌ 上传失败：" + ex.Message;
                        ModernDialog.Show(this, "分包直传失败", ex.Message, ModernDialogType.Error);
                    });
                }
            });
        }

        // =====================================================================
        // Tab 3: B 机接收下载与自动校验合并
        // =====================================================================
        void BuildRecvTab(TabPage page)
        {
            var card = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.CardBg, Padding = new Padding(14) };
            card.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card.ClientRectangle, UiTheme.CardBorder, 6);

            var lblH = new Label { Location = new Point(16, 14), Size = new Size(680, 24), Font = UiTheme.FontBold(10.2F), ForeColor = UiTheme.Primary, Text = "📥 B 机极速接收 & 自动 SHA-256 合并（支持 IDMan.exe 队列 / 内置 8~16 线程 Range 并发）" };

            var bLoadFile = UiTheme.CreateButton("📂 导入 .tbmanifest.json...", 16, 46, 180, 28, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            bLoadFile.Click += (s, e) =>
            {
                using (var ofd = new OpenFileDialog { Title = "选择 .tbmanifest.json 清单", Filter = "传输清单 (*.tbmanifest.json)|*.tbmanifest.json|JSON (*.json)|*.json" })
                    if (ofd.ShowDialog(this) == DialogResult.OK) TryLoadManifestFile(ofd.FileName);
            };
            var bPaste = UiTheme.CreateButton("📋 从剪贴板导入清单", 204, 46, 152, 28, UiTheme.PrimarySoft, UiTheme.Primary, true);
            bPaste.Click += (s, e) =>
            {
                try
                {
                    string clip = Clipboard.GetText();
                    _txtManifestInput.Text = clip;
                    LoadManifestObject(ChunkStreamEngine.ParseManifestJson(clip));
                }
                catch (Exception ex) { ModernDialog.Show(this, "清单解析失败", ex.Message, ModernDialogType.Warning); }
            };

            var lTh = new Label { Location = new Point(372, 50), Size = new Size(76, 22), Text = "Range线程:", ForeColor = UiTheme.TextSub };
            _cboRecvThreads = new ComboBox { Location = new Point(450, 48), Size = new Size(80, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboRecvThreads.Items.AddRange(new object[] { "4 线程", "8 线程", "12 线程", "16 线程" });
            _cboRecvThreads.SelectedIndex = _devCfg.RangeThreads >= 16 ? 3 : (_devCfg.RangeThreads >= 12 ? 2 : (_devCfg.RangeThreads >= 8 ? 1 : 0));

            _chkDelAfterMerge = new CheckBox { Location = new Point(544, 49), Size = new Size(164, 22), Checked = _devCfg.DeletePartsAfterMerge, Text = "合并后自动删分卷" };

            var lDir = new Label { Location = new Point(16, 84), Size = new Size(88, 22), Text = "收件箱目录:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _txtRecvDir = new TextBox { Location = new Point(108, 82), Size = new Size(504, 24), Text = _devCfg.InboxDir, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            var bPickDir = UiTheme.CreateButton("浏览...", 618, 81, 80, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            bPickDir.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            bPickDir.Click += (s, e) => { string d = FolderPicker.PickFolder("选择收件箱下载与合并目录"); if (!string.IsNullOrEmpty(d)) _txtRecvDir.Text = d; };

            _txtManifestInput = new TextBox { Visible = false };
            _lblRecvInfo = new Label { Location = new Point(16, 114), Size = new Size(682, 22), Font = UiTheme.FontBold(9F), ForeColor = UiTheme.Teal, Text = "尚未导入传输清单（点击上方「导入 .tbmanifest.json」或「从剪贴板导入清单」）" };

            _lvRecvChunks = new DoubleBufferedListView
            {
                Location = new Point(16, 140), Size = new Size(682, 198),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                View = View.Details, FullRowSelect = true, GridLines = true, BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle
            };
            _lvRecvChunks.Columns.Add("#", 44, HorizontalAlignment.Center);
            _lvRecvChunks.Columns.Add("分卷文件名", 290, HorizontalAlignment.Left);
            _lvRecvChunks.Columns.Add("大小", 96, HorizontalAlignment.Right);
            _lvRecvChunks.Columns.Add("SHA-256 前缀", 120, HorizontalAlignment.Left);
            _lvRecvChunks.Columns.Add("本机状态", 116, HorizontalAlignment.Center);

            _barRecv = new SmoothProgressBar { Location = new Point(16, 350), Size = new Size(682, 16), Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
            _lblRecvStatus = new Label { Location = new Point(16, 372), Size = new Size(682, 22), Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right, ForeColor = UiTheme.TextSub, Text = "就绪（IDM 队列下载完成后，后台守护检测到 FileShare.None 独占释放会自动校验合并）" };

            _btnIdmDl = UiTheme.CreateButton("🚀 调用 IDM 队列下载", 16, 406, 168, 36, UiTheme.Primary, Color.White, true);
            _btnIdmDl.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnIdmDl.Click += OnIdmQueueClick;

            _btnBuiltinDl = UiTheme.CreateButton("⚡ 内置多线程下载并合并", 192, 406, 190, 36, UiTheme.Success, Color.White, true);
            _btnBuiltinDl.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnBuiltinDl.Click += OnBuiltinDlAndMergeClick;

            _btnMergeNow = UiTheme.CreateButton("🔀 检查并立即合并", 390, 406, 146, 36, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnMergeNow.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnMergeNow.Click += (s, e) =>
            {
                if (_loadedManifest == null) return;
                string saveDir = GetTaskSaveDir(_loadedManifest);
                RunMergeInBackground(_loadedManifest, saveDir, _txtRecvDir.Text.Trim(), _chkDelAfterMerge.Checked);
            };

            _btnRecvCancel = UiTheme.CreateButton("停止", 544, 406, 72, 36, UiTheme.DangerSoft, UiTheme.Danger, false);
            _btnRecvCancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnRecvCancel.Enabled = false;
            _btnRecvCancel.Click += (s, e) => CancelRunning();

            card.Controls.AddRange(new Control[] { lblH, bLoadFile, bPaste, lTh, _cboRecvThreads, _chkDelAfterMerge, lDir, _txtRecvDir, bPickDir, _lblRecvInfo, _lvRecvChunks, _barRecv, _lblRecvStatus, _btnIdmDl, _btnBuiltinDl, _btnMergeNow, _btnRecvCancel });
            page.Controls.Add(card);
        }

        string GetTaskSaveDir(TransferManifestDto mf)
        {
            string baseDir = (_txtRecvDir.Text ?? "").Trim();
            if (string.IsNullOrEmpty(baseDir)) baseDir = _devCfg.InboxDir;
            return Path.Combine(baseDir, "_parts_" + (mf.TransferId ?? "task"));
        }

        void TryLoadManifestFile(string path)
        {
            try { LoadManifestObject(ChunkStreamEngine.LoadManifest(path)); }
            catch (Exception ex) { ModernDialog.Show(this, "读取清单失败", ex.Message, ModernDialogType.Error); }
        }

        void LoadManifestObject(TransferManifestDto mf)
        {
            _loadedManifest = mf;
            _lblRecvInfo.Text = string.Format("📄 {0}  |  总大小：{1}  |  共 {2} 卷  |  通道：{3}",
                mf.FileName, FormatUtil.FormatBytes(mf.TotalBytes), mf.Chunks.Count, mf.Channel ?? "unknown");

            bool isGDrive = string.Equals(mf.Channel, "gdrive", StringComparison.OrdinalIgnoreCase);
            _btnIdmDl.Enabled = !isGDrive;
            _btnIdmDl.Text = isGDrive ? "IDM 不适用(用右侧内置)" : "🚀 调用 IDM 队列下载";

            RefreshRecvChunksUi();
        }

        void RefreshRecvChunksUi()
        {
            if (_loadedManifest == null) return;
            string saveDir = GetTaskSaveDir(_loadedManifest);
            _lvRecvChunks.BeginUpdate();
            _lvRecvChunks.Items.Clear();
            foreach (var c in _loadedManifest.Chunks)
            {
                string p = Path.Combine(saveDir, ChunkStreamEngine.SanitizeSafeFileName(c.PartName));
                string st = File.Exists(p) ? (new FileInfo(p).Length == c.Size ? "✔ 已就绪" : "下载中/残卷") : "待下载";
                var li = new ListViewItem(c.Index.ToString());
                li.SubItems.Add(c.PartName);
                li.SubItems.Add(FormatUtil.FormatBytes(c.Size));
                li.SubItems.Add((c.Sha256 ?? "").Length > 12 ? c.Sha256.Substring(0, 12) + "..." : (c.Sha256 ?? ""));
                li.SubItems.Add(st);
                _lvRecvChunks.Items.Add(li);
            }
            _lvRecvChunks.EndUpdate();
        }

        void SaveRecvPrefs()
        {
            int[] thMap = { 4, 8, 12, 16 };
            _devCfg.InboxDir = _txtRecvDir.Text.Trim();
            _devCfg.RangeThreads = thMap[Math.Max(0, Math.Min(3, _cboRecvThreads.SelectedIndex))];
            _devCfg.DeletePartsAfterMerge = _chkDelAfterMerge.Checked;
            _devCfg.Save();
        }

        void OnIdmQueueClick(object sender, EventArgs e)
        {
            if (_loadedManifest == null) { ModernDialog.Show(this, "提示", "请先导入 .tbmanifest.json 清单。", ModernDialogType.Warning); return; }
            SaveRecvPrefs();
            string idm = IdmBridge.FindIdmanExe();
            if (string.IsNullOrEmpty(idm))
            {
                ModernDialog.Show(this, "未找到 IDM", "本机未检测到 IDMan.exe，请改点右侧「⚡ 内置多线程下载并合并」。", ModernDialogType.Warning);
                return;
            }
            string saveDir = GetTaskSaveDir(_loadedManifest);
            try
            {
                IdmBridge.EnqueueParts(idm, _loadedManifest, saveDir, ProxyHubConfig.Load());
                _lblRecvStatus.Text = "✔ 已将全部分卷加入 IDM 下载队列（目标：" + saveDir + "），下载完成后守护或点「合并」自动验证还原。";
                ModernDialog.Show(this, "已交给 IDM 下载", "已将 " + _loadedManifest.Chunks.Count + " 个分卷推送到 IDM 队列！\n当 IDM 下载完毕后，工具箱后台守护将自动验证合并到：\n" + _devCfg.InboxDir, ModernDialogType.Success);
            }
            catch (Exception ex) { ModernDialog.Show(this, "调用 IDM 失败", ex.Message, ModernDialogType.Error); }
        }

        void OnBuiltinDlAndMergeClick(object sender, EventArgs e)
        {
            if (_loadedManifest == null) { ModernDialog.Show(this, "提示", "请先导入 .tbmanifest.json 清单。", ModernDialogType.Warning); return; }
            SaveRecvPrefs();
            string saveDir = GetTaskSaveDir(_loadedManifest);
            string finalOutDir = _devCfg.InboxDir;
            int threads = _devCfg.RangeThreads;
            bool delParts = _chkDelAfterMerge.Checked;
            var mf = _loadedManifest;
            var hubCfg = ProxyHubConfig.Load();

            CancelRunning();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _btnBuiltinDl.Enabled = false;
            _btnRecvCancel.Enabled = true;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    Directory.CreateDirectory(saveDir);
                    string bearer = string.Equals(mf.Channel, "gdrive", StringComparison.OrdinalIgnoreCase) ? "gdrive"
                        : (string.Equals(mf.Channel, "onedrive", StringComparison.OrdinalIgnoreCase) ? "onedrive" : null);

                    long doneSoFar = 0;
                    long total = Math.Max(1, mf.TotalBytes);

                    for (int i = 0; i < mf.Chunks.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var c = mf.Chunks[i];
                        string partPath = Path.Combine(saveDir, ChunkStreamEngine.SanitizeSafeFileName(c.PartName));
                        if (File.Exists(partPath) && new FileInfo(partPath).Length == c.Size)
                        {
                            doneSoFar += c.Size;
                            continue;
                        }
                        string url = c.DownloadUrl;
                        if (bearer == "onedrive" && !string.IsNullOrEmpty(c.FileId))
                            url = CloudChunkTransferEngine.RefreshOneDriveDownloadUrl(c.FileId, hubCfg);

                        int idx = i;
                        MultiThreadHttpDownloader.DownloadFile(url, partPath, c.Size, bearer == "onedrive" ? null : bearer, hubCfg, threads, ct, (got, ptot) =>
                        {
                            int pct = (int)Math.Min(85, (doneSoFar + got) * 85 / total);
                            SafeUi(() =>
                            {
                                _barRecv.Value = pct;
                                _lblRecvStatus.Text = string.Format("正在 {0} 线程下载分卷 {1}/{2}：{3} ({4}/{5})",
                                    threads, idx + 1, mf.Chunks.Count, c.PartName, FormatUtil.FormatBytes(got), FormatUtil.FormatBytes(ptot));
                            });
                        });
                        doneSoFar += c.Size;
                        SafeUi(RefreshRecvChunksUi);
                    }

                    string outFile = ChunkStreamEngine.MergeAndVerify(mf, saveDir, finalOutDir, delParts, ct, (md, mt, msg) =>
                    {
                        int pct = 85 + (int)Math.Min(15, mt > 0 ? md * 15 / mt : 15);
                        SafeUi(() => { _barRecv.Value = pct; _lblRecvStatus.Text = msg; });
                    });

                    if (delParts) { try { if (Directory.Exists(saveDir) && Directory.GetFiles(saveDir).Length == 0) Directory.Delete(saveDir, false); } catch { } }

                    SafeUi(() =>
                    {
                        _btnBuiltinDl.Enabled = true;
                        _btnRecvCancel.Enabled = false;
                        _barRecv.Value = 100;
                        RefreshRecvChunksUi();
                        ModernDialog.Show(this, "接收并合并成功", "✔ 文件已校验 SHA-256 并安全落盘：\n" + outFile, ModernDialogType.Success);
                    });
                }
                catch (Exception ex)
                {
                    SafeUi(() =>
                    {
                        _btnBuiltinDl.Enabled = true;
                        _btnRecvCancel.Enabled = false;
                        _lblRecvStatus.Text = "❌ 接收失败：" + ex.Message;
                        ModernDialog.Show(this, "接收下载失败", ex.Message, ModernDialogType.Error);
                    });
                }
            });
        }

        void RunMergeInBackground(TransferManifestDto mf, string partsDir, string outDir, bool delParts)
        {
            CancelRunning();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string outFile = ChunkStreamEngine.MergeAndVerify(mf, partsDir, outDir, delParts, ct, (d, tot, msg) =>
                    {
                        SafeUi(() => { _barSplit.Value = _barRecv.Value = tot > 0 ? (int)Math.Min(100, d * 100 / tot) : 100; _lblSplitStatus.Text = _lblRecvStatus.Text = msg; });
                    });
                    SafeUi(() => ModernDialog.Show(this, "合并完成", "✔ 已通过 SHA-256 校验并还原：\n" + outFile, ModernDialogType.Success));
                }
                catch (Exception ex)
                {
                    SafeUi(() => ModernDialog.Show(this, "合并未就绪/失败", ex.Message, ModernDialogType.Warning));
                }
            });
        }

        void SafeUi(Action act)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { if (InvokeRequired) BeginInvoke(act); else act(); } catch { }
        }
    }
}
