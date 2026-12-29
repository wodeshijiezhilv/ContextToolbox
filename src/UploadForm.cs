// UploadForm.cs
// Altare 视频前景上传与 FFmpeg 压缩进度面板（支持一键「⬇ 转入云端后台队列」）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Media;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ContextToolbox
{
    internal class UploadLaunchOptions
    {
        public List<string> Files = new List<string>();
        public int Days = 7;
        public bool CompressEnabled = false;
        public string PresetId = "balanced";
        public bool AutoStart = false;
    }

    internal class UploadForm : Form
    {
        const int FormWidth = 680;
        const int CompactHeight = 476;
        const int ExpandedHeight = 680;

        AppConfig _cfg;
        readonly UploadLaunchOptions _opts;
        readonly List<string> _queuedFiles = new List<string>();
        readonly List<UploadResultItem> _results = new List<UploadResultItem>();
        readonly object _queueLock = new object();

        CancellationTokenSource _cts;
        ManualResetEventSlim _pauseGate = new ManualResetEventSlim(true);
        Stopwatch _activeUploadSw;
        bool _started, _finished, _isPaused, _isExpanded, _hasAutoExpandedOnError;

        Label _lblTitle, _lblBadge, _lblFileInfo, _lblSubInfo;
        ComboBox _cboDays, _cboPreset;
        CheckBox _chkCompress;
        LinkLabel _lnkFfmpegStatus;
        Button _btnAddFiles, _btnSendToBg, _btnStartNow;

        SmoothProgressBar _progressBar;
        Label _lblPercent, _lblSizeInfo, _lblQueueInfo;
        Label _lblMetric1Title, _valSpeed, _valElapsed, _valEta;
        Label _lblStatusIcon, _lblStatusText;

        TextBox _txtLinks;
        Button _btnCopyLinks, _btnOpenBrowser, _btnOpenCenter, _btnDeleteUploaded;
        Button _btnToggleLog, _btnPauseResume, _btnCancelClose;
        CheckBox _chkAutoClose;
        NumericUpDown _numAutoCloseSec;
        System.Windows.Forms.Timer _autoCloseTimer;
        int _autoCloseRemain;

        Panel _logPanel;
        RichTextBox _txtLog;
        CheckBox _chkAutoScroll;
        readonly StringBuilder _logBuffer = new StringBuilder();
        readonly string _logFilePath;
        readonly ToolTip _toolTip = new ToolTip();

        public UploadForm(AppConfig cfg, UploadLaunchOptions opts)
        {
            _cfg = cfg;
            _opts = opts ?? new UploadLaunchOptions();
            foreach (string f in _opts.Files)
            {
                if (!string.IsNullOrEmpty(f) && File.Exists(f) && !_queuedFiles.Contains(f))
                    _queuedFiles.Add(f);
            }

            Directory.CreateDirectory(AppPaths.LogDir);
            _logFilePath = Path.Combine(AppPaths.LogDir, "upload_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".log");

            InitializeUi();
            RefreshFfmpegStatus();
            RefreshPreFlightInfo();

            Shown += (s, e) =>
            {
                if (_opts.AutoStart && _queuedFiles.Count > 0) StartWorkflow();
            };
        }

        void InitializeUi()
        {
            DoubleBuffered = true;
            UiTheme.ApplyFormBase(this);
            Text = "右键菜单工具箱 — ☁ 视频上传与 FFmpeg 压缩";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(FormWidth, CompactHeight);
            AllowDrop = true;
            DragEnter += (s, e) => { if (!_finished && e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            DragDrop += (s, e) =>
            {
                if (_finished) return;
                var arr = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (arr == null) return;
                lock (_queueLock) { foreach (string p in arr) if (File.Exists(p) && !_queuedFiles.Contains(p)) _queuedFiles.Add(p); }
                RefreshPreFlightInfo();
            };
            FormClosing += OnFormClosing;

            var headerCard = new Panel { Location = new Point(14, 12), Size = new Size(FormWidth - 28, 76), BackColor = UiTheme.CardBg };
            headerCard.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, headerCard.ClientRectangle, UiTheme.CardBorder, 6);
            _lblTitle = new Label { Location = new Point(14, 10), Size = new Size(460, 22), Font = UiTheme.FontBold(10.5F), ForeColor = UiTheme.Primary, Text = "☁ " + _cfg.ProviderShortName + " 云端分享" };
            _lblBadge = new Label { Location = new Point(FormWidth - 28 - 118, 10), Size = new Size(104, 22), TextAlign = ContentAlignment.MiddleCenter, Font = UiTheme.FontBold(8.5F), BackColor = UiTheme.PrimarySoft, ForeColor = UiTheme.Primary, Text = "等待开始" };
            _lblFileInfo = new Label { Location = new Point(14, 35), Size = new Size(FormWidth - 56, 18), Font = UiTheme.FontRegular(8.5F), ForeColor = UiTheme.TextMain };
            _lblSubInfo = new Label { Location = new Point(14, 53), Size = new Size(FormWidth - 56, 18), Font = UiTheme.FontRegular(8.2F), ForeColor = UiTheme.TextSub };
            headerCard.Controls.AddRange(new Control[] { _lblTitle, _lblBadge, _lblFileInfo, _lblSubInfo });

            var optCard = new Panel { Location = new Point(14, 96), Size = new Size(FormWidth - 28, 78), BackColor = UiTheme.CardBg };
            optCard.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, optCard.ClientRectangle, UiTheme.CardBorder, 6);

            var lblDays = new Label { Location = new Point(14, 14), Size = new Size(64, 22), Text = "保留天数:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboDays = new ComboBox { Location = new Point(78, 12), Size = new Size(90, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboDays.Items.AddRange(new object[] { "1 天", "3 天", "7 天", "30 天", "永久保留" });
            int dInit = _opts.Days >= 0 ? _opts.Days : _cfg.DefaultDays;
            _cboDays.SelectedIndex = dInit == 0 ? 4 : (dInit == 1 ? 0 : (dInit == 3 ? 1 : (dInit == 30 ? 3 : 2)));
            _cboDays.SelectedIndexChanged += (s, e) => RefreshPreFlightInfo();

            _chkCompress = new CheckBox { Location = new Point(182, 13), Size = new Size(168, 22), Text = "调用 FFmpeg 压缩后上传", Font = UiTheme.FontBold(8.8F), ForeColor = UiTheme.Purple, Checked = _opts.CompressEnabled };
            _chkCompress.CheckedChanged += (s, e) => { _cboPreset.Enabled = _chkCompress.Checked && !_started; RefreshPreFlightInfo(); };

            _cboPreset = new ComboBox { Location = new Point(354, 12), Size = new Size(184, 24), DropDownStyle = ComboBoxStyle.DropDownList, Enabled = _opts.CompressEnabled };
            int pIdx = 0;
            string pInit = !string.IsNullOrEmpty(_opts.PresetId) ? _opts.PresetId : _cfg.FfmpegPreset;
            for (int i = 0; i < FfmpegCompressor.Presets.Length; i++)
            {
                _cboPreset.Items.Add(FfmpegCompressor.Presets[i].Name);
                if (string.Equals(FfmpegCompressor.Presets[i].Id, pInit, StringComparison.OrdinalIgnoreCase)) pIdx = i;
            }
            _cboPreset.SelectedIndex = pIdx;

            _btnStartNow = UiTheme.CreateButton("🚀 开始上传", 548, 10, 92, 30, UiTheme.Primary, Color.White, true);
            _btnStartNow.Click += (s, e) => StartWorkflow();

            _lnkFfmpegStatus = new LinkLabel { Location = new Point(14, 46), Size = new Size(390, 20), Font = UiTheme.FontRegular(8.2F), LinkBehavior = LinkBehavior.HoverUnderline };
            _lnkFfmpegStatus.LinkClicked += (s, e) => OpenSettings();

            _btnSendToBg = UiTheme.CreateButton("⬇ 转入后台队列", 428, 44, 112, 24, UiTheme.PrimarySoft, UiTheme.Primary, true);
            _btnSendToBg.Font = UiTheme.FontRegular(8.2F);
            _btnSendToBg.Click += OnSendToBgClick;

            _btnAddFiles = UiTheme.CreateButton("+ 添加文件", 548, 44, 92, 24, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnAddFiles.Font = UiTheme.FontRegular(8.2F);
            _btnAddFiles.Click += (s, e) =>
            {
                using (var ofd = new OpenFileDialog { Title = "选择视频", Multiselect = true, Filter = "视频文件|*.mp4;*.mkv;*.mov;*.avi;*.wmv;*.flv;*.webm;*.m4v;*.ts|所有文件|*.*" })
                {
                    if (ofd.ShowDialog(this) == DialogResult.OK)
                    {
                        lock (_queueLock) { foreach (string f in ofd.FileNames) if (!_queuedFiles.Contains(f)) _queuedFiles.Add(f); }
                        RefreshPreFlightInfo();
                    }
                }
            };
            optCard.Controls.AddRange(new Control[] { lblDays, _cboDays, _chkCompress, _cboPreset, _btnStartNow, _lnkFfmpegStatus, _btnSendToBg, _btnAddFiles });

            _progressBar = new SmoothProgressBar { Location = new Point(14, 184), Size = new Size(FormWidth - 28, 14), Maximum = 1000 };
            _lblPercent = new Label { Location = new Point(14, 202), Size = new Size(100, 18), Font = UiTheme.FontBold(9F), ForeColor = UiTheme.Primary, Text = "0.0%" };
            _lblSizeInfo = new Label { Location = new Point(120, 202), Size = new Size(340, 18), Font = UiTheme.FontRegular(8.5F), ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleCenter, Text = "-- / --" };
            _lblQueueInfo = new Label { Location = new Point(470, 202), Size = new Size(FormWidth - 484, 18), Font = UiTheme.FontRegular(8.5F), ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleRight, Text = "队列: 0 / 0" };

            int cardW = (FormWidth - 28 - 20) / 3;
            Label d2, d3;
            var c1 = BuildMetricCard("当前速率", "--", 14, 226, cardW, out _lblMetric1Title, out _valSpeed);
            var c2 = BuildMetricCard("已用时间", "0 秒", 14 + cardW + 10, 226, cardW, out d2, out _valElapsed);
            var c3 = BuildMetricCard("预计剩余", "--", 14 + (cardW + 10) * 2, 226, cardW, out d3, out _valEta);

            var statusCard = new Panel { Location = new Point(14, 286), Size = new Size(FormWidth - 28, 34), BackColor = UiTheme.CardBg };
            statusCard.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, statusCard.ClientRectangle, UiTheme.CardBorder, 5);
            _lblStatusIcon = new Label { Location = new Point(10, 6), Size = new Size(22, 22), Font = new Font("Segoe UI Symbol", 10F, FontStyle.Bold), ForeColor = UiTheme.Primary, Text = "●", TextAlign = ContentAlignment.MiddleCenter };
            _lblStatusText = new Label { Location = new Point(34, 7), Size = new Size(FormWidth - 72, 20), Font = UiTheme.FontRegular(8.6F), ForeColor = UiTheme.TextMain, Text = "确认选项后点击「开始上传」，或点「⬇ 转入后台队列」静默挂起" };
            statusCard.Controls.AddRange(new Control[] { _lblStatusIcon, _lblStatusText });

            var resultCard = new Panel { Location = new Point(14, 328), Size = new Size(FormWidth - 28, 96), BackColor = UiTheme.CardBg };
            resultCard.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, resultCard.ClientRectangle, UiTheme.CardBorder, 6);
            var lblRes = new Label { Location = new Point(12, 8), Size = new Size(260, 18), Font = UiTheme.FontBold(8.5F), ForeColor = UiTheme.TextSub, Text = "分享链接（完成后自动复制）" };
            _txtLinks = new TextBox { Location = new Point(12, 28), Size = new Size(FormWidth - 52, 28), ReadOnly = true, Multiline = true, BackColor = Color.FromArgb(249, 250, 252), BorderStyle = BorderStyle.FixedSingle, Font = new Font("Consolas", 8.5F), Text = "等待上传完成后生成链接..." };
            _btnCopyLinks = UiTheme.CreateButton("📋 复制链接", 12, 62, 108, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnCopyLinks.Enabled = false;
            _btnCopyLinks.Click += (s, e) => { if (UiTheme.CopyTextSafe(BuildClipboardText())) _btnCopyLinks.Text = "✔ 已复制"; };
            _btnOpenBrowser = UiTheme.CreateButton("🌐 浏览器试播", 128, 62, 114, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnOpenBrowser.Enabled = false;
            _btnOpenBrowser.Click += (s, e) => { if (_results.Count > 0) UiTheme.OpenUrlSafe(_results[0].Url); };
            _btnOpenCenter = UiTheme.CreateButton("🧰 控制中心", 250, 62, 104, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnOpenCenter.Click += (s, e) => { try { Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--center") { UseShellExecute = false }); } catch { } };
            _btnDeleteUploaded = UiTheme.CreateButton("🗑 撤回删除", FormWidth - 28 - 112, 62, 100, 26, UiTheme.DangerSoft, UiTheme.Danger, false);
            _btnDeleteUploaded.Enabled = false;
            _btnDeleteUploaded.Click += OnDeleteUploadedClick;
            resultCard.Controls.AddRange(new Control[] { lblRes, _txtLinks, _btnCopyLinks, _btnOpenBrowser, _btnOpenCenter, _btnDeleteUploaded });

            int footY = 434;
            _btnToggleLog = UiTheme.CreateButton("展开日志 ▼", 14, footY, 96, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnToggleLog.Click += (s, e) => ToggleLogPanel();
            _chkAutoClose = new CheckBox { Location = new Point(120, footY + 5), Size = new Size(106, 20), Text = "完成后关闭", ForeColor = UiTheme.TextSub, Checked = _cfg.AutoClose };
            _chkAutoClose.CheckedChanged += (s, e) => SaveAutoClose();
            _numAutoCloseSec = new NumericUpDown { Location = new Point(226, footY + 4), Size = new Size(46, 22), Minimum = 1, Maximum = 60, Value = Math.Max(1, Math.Min(60, _cfg.AutoCloseSec)) };
            _numAutoCloseSec.ValueChanged += (s, e) => SaveAutoClose();
            var lblSec = new Label { Location = new Point(276, footY + 6), Size = new Size(26, 18), Text = "秒", ForeColor = UiTheme.TextSub };
            _btnPauseResume = UiTheme.CreateButton("⏸ 暂停", FormWidth - 208, footY, 90, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnPauseResume.Enabled = false;
            _btnPauseResume.Click += OnPauseResumeClick;
            _btnCancelClose = UiTheme.CreateButton("关闭", FormWidth - 110, footY, 96, 30, UiTheme.BtnNeutral, UiTheme.TextMain, true);
            _btnCancelClose.Click += OnCancelOrCloseClick;

            _logPanel = new Panel { Location = new Point(14, CompactHeight + 4), Size = new Size(FormWidth - 28, ExpandedHeight - CompactHeight - 16), BackColor = UiTheme.CardBg, Visible = false };
            _logPanel.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, _logPanel.ClientRectangle, UiTheme.CardBorder, 6);
            _txtLog = new RichTextBox { Location = new Point(8, 8), Size = new Size(_logPanel.Width - 16, _logPanel.Height - 44), BackColor = UiTheme.LogBg, ForeColor = UiTheme.LogText, BorderStyle = BorderStyle.None, ReadOnly = true, Font = new Font("Consolas", 8.5F), WordWrap = false };
            _chkAutoScroll = new CheckBox { Location = new Point(10, _logPanel.Height - 28), Size = new Size(100, 20), Text = "自动滚动", Checked = true, ForeColor = UiTheme.TextSub };
            var btnCopyLog = UiTheme.CreateButton("复制日志", _logPanel.Width - 202, _logPanel.Height - 31, 88, 24, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnCopyLog.Click += (s, e) => { if (UiTheme.CopyTextSafe(_logBuffer.ToString())) btnCopyLog.Text = "✔ 已复制"; };
            var btnOpenLogDir = UiTheme.CreateButton("日志目录", _logPanel.Width - 106, _logPanel.Height - 31, 96, 24, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnOpenLogDir.Click += (s, e) => { try { Process.Start("explorer.exe", AppPaths.LogDir); } catch { } };
            _logPanel.Controls.AddRange(new Control[] { _txtLog, _chkAutoScroll, btnCopyLog, btnOpenLogDir });

            Controls.AddRange(new Control[]
            {
                headerCard, optCard, _progressBar, _lblPercent, _lblSizeInfo, _lblQueueInfo,
                c1, c2, c3, statusCard, resultCard,
                _btnToggleLog, _chkAutoClose, _numAutoCloseSec, lblSec, _btnPauseResume, _btnCancelClose, _logPanel
            });
        }

        Panel BuildMetricCard(string title, string val, int x, int y, int w, out Label lblTitle, out Label lblVal)
        {
            var pnl = new Panel { Location = new Point(x, y), Size = new Size(w, 52), BackColor = UiTheme.CardBg };
            pnl.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, pnl.ClientRectangle, UiTheme.CardBorder, 6);
            lblTitle = new Label { Location = new Point(10, 6), Size = new Size(w - 20, 16), Font = UiTheme.FontRegular(8F), ForeColor = UiTheme.TextSub, Text = title };
            lblVal = new Label { Location = new Point(10, 24), Size = new Size(w - 20, 22), Font = UiTheme.FontBold(10.5F), ForeColor = UiTheme.TextMain, Text = val };
            pnl.Controls.AddRange(new Control[] { lblTitle, lblVal });
            return pnl;
        }

        int GetSelectedDays() { int[] m = { 1, 3, 7, 30, 0 }; return m[Math.Max(0, Math.Min(4, _cboDays.SelectedIndex))]; }
        string GetSelectedPreset() { return FfmpegCompressor.Presets[Math.Max(0, Math.Min(FfmpegCompressor.Presets.Length - 1, _cboPreset.SelectedIndex))].Id; }

        void RefreshFfmpegStatus()
        {
            string ff = FfmpegCompressor.FindFfmpeg(_cfg.FfmpegPath);
            if (!string.IsNullOrEmpty(ff)) { _lnkFfmpegStatus.LinkColor = UiTheme.Success; _lnkFfmpegStatus.Text = "✔ FFmpeg 已就绪（点击修改设置）"; _toolTip.SetToolTip(_lnkFfmpegStatus, ff); }
            else { _lnkFfmpegStatus.LinkColor = UiTheme.Warning; _lnkFfmpegStatus.Text = "⚠ 未检测到 ffmpeg.exe — 点击配置"; }
        }

        void OpenSettings()
        {
            if (_started && !_finished) return;
            using (var dlg = new SettingsForm(_cfg))
            {
                if (dlg.ShowDialog(this) == DialogResult.OK && dlg.SavedConfig != null)
                {
                    _cfg = dlg.SavedConfig;
                    RefreshFfmpegStatus();
                    RefreshPreFlightInfo();
                }
            }
        }

        void RefreshPreFlightInfo()
        {
            List<string> snap;
            lock (_queueLock) snap = new List<string>(_queuedFiles);
            if (snap.Count == 0) { _lblFileInfo.Text = "尚未选择文件 — 请拖入或点击添加"; _btnStartNow.Enabled = false; return; }
            long total = 0;
            bool nonMp4 = false;
            foreach (string f in snap)
            {
                try { total += new FileInfo(f).Length; } catch { }
                if (FormatUtil.IsVideoExtension(f) && !FormatUtil.IsBrowserFriendlyVideo(f)) nonMp4 = true;
            }
            _lblFileInfo.Text = snap.Count == 1
                ? string.Format("文件：{0}（{1}）", Path.GetFileName(snap[0]), FormatUtil.FormatBytes(total))
                : string.Format("队列共 {0} 个文件（合计 {1}）：{2} 等", snap.Count, FormatUtil.FormatBytes(total), Path.GetFileName(snap[0]));
            int days = GetSelectedDays();
            string daysDesc = days > 0 ? string.Format("保留 {0} 天", days) : "长期保留 (keep/)";
            _lblSubInfo.ForeColor = (nonMp4 && !_chkCompress.Checked) ? UiTheme.Warning : UiTheme.TextSub;
            _lblSubInfo.Text = (nonMp4 && !_chkCompress.Checked)
                ? string.Format("⚠ 含非 MP4 格式，建议勾选 FFmpeg 压缩以确保手机直接播放 · {0}", daysDesc)
                : string.Format("{0} · {1} 桶：{2}", daysDesc, _cfg.ProviderShortName, _cfg.Bucket);
            if (!_started) { _lblQueueInfo.Text = string.Format("队列: 0 / {0}", snap.Count); _lblSizeInfo.Text = "0 B / " + FormatUtil.FormatBytes(total); _btnStartNow.Enabled = true; }
        }

        void OnSendToBgClick(object sender, EventArgs e)
        {
            if (_started) return;
            List<string> snap;
            lock (_queueLock) snap = new List<string>(_queuedFiles);
            if (snap.Count == 0) return;
            var cmd = new DaemonCommand { Action = "enqueue_cloud", Files = snap, Days = GetSelectedDays(), Compress = _chkCompress.Checked, Preset = GetSelectedPreset() };
            _btnSendToBg.Enabled = false;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                bool ok = DaemonClient.SendCommand(cmd, true);
                UiInvoke(() =>
                {
                    if (ok) Close();
                    else { _btnSendToBg.Enabled = true; ModernDialog.Show(this, "投递失败", "无法连接到统一托盘守护，请重试。", ModernDialogType.Error); }
                });
            });
        }

        void StartWorkflow()
        {
            if (_started) return;
            if (!_cfg.HasCloudCredentials()) { OpenSettings(); return; }
            bool wantCmp = _chkCompress.Checked;
            string ff = wantCmp ? FfmpegCompressor.FindFfmpeg(_cfg.FfmpegPath) : null;
            if (wantCmp && string.IsNullOrEmpty(ff))
            {
                var r = MessageBox.Show("未检测到 ffmpeg.exe。\n点「是」去设置指定路径，点「否」直接原文件上传。", "未找到 FFmpeg", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning);
                if (r == DialogResult.Yes) { OpenSettings(); return; }
                if (r == DialogResult.Cancel) return;
                wantCmp = false; _chkCompress.Checked = false;
            }

            _started = true; _finished = false;
            _cts = new CancellationTokenSource(); _pauseGate.Set();
            int days = GetSelectedDays(); string preset = GetSelectedPreset();
            _cboDays.Enabled = false; _chkCompress.Enabled = false; _cboPreset.Enabled = false;
            _btnAddFiles.Enabled = false; _btnSendToBg.Enabled = false; _btnStartNow.Enabled = false; _btnStartNow.Text = "执行中...";
            _btnPauseResume.Enabled = true; _btnCancelClose.Text = "取消任务"; _btnCancelClose.BackColor = UiTheme.DangerSoft; _btnCancelClose.ForeColor = UiTheme.Danger;
            TaskbarProgress.SetState(Handle, TaskbarState.Normal);

            new Thread(() => RunWorker(days, wantCmp, ff, preset)) { IsBackground = true }.Start();
        }

        void RunWorker(int days, bool wantCmp, string ffExe, string preset)
        {
            var s3 = new S3Client(_cfg);
            var totalSw = Stopwatch.StartNew();
            int idx = 0;
            try
            {
                while (true)
                {
                    string filePath = null; int totalCount;
                    lock (_queueLock) { totalCount = _queuedFiles.Count; if (idx < totalCount) filePath = _queuedFiles[idx]; }
                    if (filePath == null) break;
                    _cts.Token.ThrowIfCancellationRequested();

                    string origName = Path.GetFileName(filePath);
                    long origSize = new FileInfo(filePath).Length;
                    string actualPath = filePath, tempCmp = null, cmpNote = "";
                    bool didCmp = false;

                    UiInvoke(() =>
                    {
                        _lblQueueInfo.Text = string.Format("队列: {0} / {1}", idx + 1, totalCount);
                        _lblFileInfo.Text = string.Format("当前文件：{0}（{1}）", origName, FormatUtil.FormatBytes(origSize));
                    });

                    if (wantCmp && FormatUtil.IsVideoExtension(filePath))
                    {
                        UiInvoke(() =>
                        {
                            _lblTitle.Text = "🎬 正在 FFmpeg 压缩..."; _lblTitle.ForeColor = UiTheme.Purple;
                            _lblBadge.Text = "FFmpeg 压缩"; _lblBadge.BackColor = UiTheme.PurpleSoft; _lblBadge.ForeColor = UiTheme.Purple;
                            _lblMetric1Title.Text = "编码倍速"; _progressBar.SetColors(Color.FromArgb(148, 102, 232), UiTheme.Purple);
                            _progressBar.IsMarquee = true;
                        });
                        var cr = FfmpegCompressor.CompressVideo(ffExe, filePath, preset, _pauseGate, _cts.Token, p =>
                        {
                            UiInvoke(() =>
                            {
                                if (p.Fraction >= 0) { _progressBar.IsMarquee = false; int v = (int)Math.Min(1000, Math.Max(0, p.Fraction * 1000)); _progressBar.Value = v; _lblPercent.Text = string.Format("{0:P1}", p.Fraction); TaskbarProgress.SetValue(Handle, (ulong)v, 1000); }
                                _lblSizeInfo.Text = string.Format("原 {0} → {1}", FormatUtil.FormatBytes(origSize), FormatUtil.FormatBytes(p.CurrentBytes));
                                _valSpeed.Text = p.SpeedX > 0 ? string.Format("{0:F2}x", p.SpeedX) : "--";
                                _valElapsed.Text = FormatUtil.FormatDuration(p.ElapsedSec);
                                _valEta.Text = p.EtaSec >= 0 ? FormatUtil.FormatDuration(p.EtaSec) : "--";
                                _lblStatusText.Text = p.StatusText;
                            });
                        }, m => AppendLog("[FFmpeg] " + m, Color.Plum));
                        if (cr.UsedCompressed) { actualPath = cr.OutputPath; tempCmp = cr.OutputPath; didCmp = true; if (!origName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) origName = Path.GetFileNameWithoutExtension(origName) + ".mp4"; }
                        cmpNote = cr.Summary;
                    }

                    try
                    {
                        long upSize = new FileInfo(actualPath).Length;
                        var upSw = new Stopwatch();
                        _activeUploadSw = upSw;
                        if (!_isPaused) upSw.Start();
                        long lastTick = 0;
                        UiInvoke(() =>
                        {
                            _lblTitle.Text = "☁ 正在上传到 " + _cfg.ProviderShortName + "..."; _lblTitle.ForeColor = UiTheme.Primary;
                            _lblBadge.Text = "上传中"; _lblBadge.BackColor = UiTheme.PrimarySoft; _lblBadge.ForeColor = UiTheme.Primary;
                            _lblMetric1Title.Text = "上传速度"; _progressBar.SetColors(Color.FromArgb(51, 153, 255), UiTheme.Primary);
                            _progressBar.IsMarquee = false; _progressBar.Value = 0;
                        });

                        string key = s3.UploadFile(actualPath, origName, days, _pauseGate, _cts.Token, (sent, total, st) =>
                        {
                            long now = Environment.TickCount;
                            if (sent < total && Math.Abs(now - lastTick) < 100) return;
                            lastTick = now;
                            double el = Math.Max(0.1, upSw.Elapsed.TotalSeconds);
                            double bps = sent / el;
                            double eta = bps > 10 ? (total - sent) / bps : -1;
                            double frac = total > 0 ? Math.Min(1.0, (double)sent / total) : 1.0;
                            UiInvoke(() =>
                            {
                                int v = (int)Math.Min(1000, Math.Max(0, frac * 1000));
                                _progressBar.Value = v; _lblPercent.Text = string.Format("{0:P1}", frac);
                                _lblSizeInfo.Text = string.Format("{0} / {1}", FormatUtil.FormatBytes(sent), FormatUtil.FormatBytes(total));
                                _valSpeed.Text = FormatUtil.FormatBytes((long)bps) + "/s";
                                _valElapsed.Text = FormatUtil.FormatDuration(el);
                                _valEta.Text = eta >= 0 ? FormatUtil.FormatDuration(eta) : "--";
                                _lblStatusText.Text = string.IsNullOrEmpty(cmpNote) ? st : (cmpNote + " · " + st);
                                TaskbarProgress.SetValue(Handle, (ulong)v, 1000);
                            });
                        }, m => AppendLog("[U3] " + m, Color.LightGreen));

                        var linkRes = ShortLinkService.BuildShareLink(_cfg, s3, key, days, m => AppendLog("[Link] " + m, Color.SkyBlue));
                        _results.Add(new UploadResultItem { LocalPath = filePath, OrigName = origName, OrigSize = origSize, UploadedSize = upSize, Compressed = didCmp, Key = key, Url = linkRes.ShareUrl, Days = days, LinkValidDays = Math.Min(days, 7), ExpireLocal = DateTime.Now.AddDays(days), Success = true });
                        HistoryStore.Upsert(new HistoryEntry { Key = key, OrigName = origName, Size = upSize, OrigSize = origSize, Days = days, Compressed = didCmp, UploadedUtc = DateTime.UtcNow.ToString("o"), LastUrl = linkRes.RawPresigned, ShortUrl = linkRes.ShareUrl });
                        AppendLog("✔ 完成：" + origName + " -> " + linkRes.ShareUrl, Color.LimeGreen);
                    }
                    finally
                    {
                        _activeUploadSw = null;
                        if (!string.IsNullOrEmpty(tempCmp)) FfmpegCompressor.TryDelete(tempCmp);
                    }
                    idx++;
                }
                UiInvoke(() => OnCompleted(totalSw.Elapsed.TotalSeconds));
            }
            catch (OperationCanceledException) { UiInvoke(OnCancelled); }
            catch (Exception ex) { AppendLog("[ERROR] " + ex.Message, Color.Salmon); UiInvoke(() => OnFailed(ex.Message)); }
        }

        void OnCompleted(double sec)
        {
            _finished = true; _progressBar.IsMarquee = false; _progressBar.SetColors(Color.FromArgb(40, 167, 69), UiTheme.Success); _progressBar.Value = 1000;
            _lblPercent.Text = "100.0%"; _lblPercent.ForeColor = UiTheme.Success;
            _lblTitle.Text = "✔ 上传完成！链接已复制到剪贴板"; _lblTitle.ForeColor = UiTheme.Success;
            _lblBadge.Text = "✔ 已完成"; _lblBadge.BackColor = UiTheme.SuccessSoft; _lblBadge.ForeColor = UiTheme.Success;
            _lblStatusIcon.Text = "✔"; _lblStatusIcon.ForeColor = UiTheme.Success;
            _lblStatusText.Text = string.Format("共完成 {0} 个文件 · 耗时 {1}", _results.Count, FormatUtil.FormatDuration(sec));
            TaskbarProgress.SetState(Handle, TaskbarState.NoProgress);
            string clip = BuildClipboardText(); _txtLinks.Text = clip; UiTheme.CopyTextSafe(clip);
            _btnCopyLinks.Enabled = true; _btnOpenBrowser.Enabled = _results.Count > 0; _btnDeleteUploaded.Enabled = _results.Count > 0;
            _btnPauseResume.Enabled = false; _btnCancelClose.Text = "关闭"; _btnCancelClose.BackColor = UiTheme.Success; _btnCancelClose.ForeColor = Color.White;
            try { SystemSounds.Asterisk.Play(); } catch { }
            if (_chkAutoClose.Checked)
            {
                _autoCloseRemain = (int)_numAutoCloseSec.Value;
                _autoCloseTimer = new System.Windows.Forms.Timer { Interval = 1000 };
                _autoCloseTimer.Tick += (s, e) => { if (--_autoCloseRemain <= 0) { _autoCloseTimer.Stop(); Close(); } else _btnCancelClose.Text = string.Format("关闭 ({0}s)", _autoCloseRemain); };
                _autoCloseTimer.Start();
            }
        }

        void OnCancelled()
        {
            _finished = true; _progressBar.IsMarquee = false; _lblTitle.Text = "任务已取消"; _lblBadge.Text = "已取消";
            _btnPauseResume.Enabled = false; _btnCancelClose.Text = "关闭"; _btnCancelClose.Enabled = true;
            TaskbarProgress.SetState(Handle, TaskbarState.NoProgress);
        }

        void OnFailed(string err)
        {
            _finished = true; _progressBar.IsMarquee = false; _progressBar.SetColors(Color.FromArgb(235, 95, 99), UiTheme.Danger);
            _lblTitle.Text = "❌ 上传失败"; _lblTitle.ForeColor = UiTheme.Danger; _lblBadge.Text = "❌ 失败"; _lblBadge.BackColor = UiTheme.DangerSoft; _lblBadge.ForeColor = UiTheme.Danger;
            _lblStatusText.Text = FormatUtil.Ellipsis(err.Replace("\r", " ").Replace("\n", " "), 84);
            _btnPauseResume.Enabled = false; _btnCancelClose.Text = "关闭"; _btnCancelClose.Enabled = true; _btnCancelClose.BackColor = UiTheme.Danger; _btnCancelClose.ForeColor = Color.White;
            TaskbarProgress.SetState(Handle, TaskbarState.Error);
            if (!_hasAutoExpandedOnError) { _hasAutoExpandedOnError = true; if (!_isExpanded) ToggleLogPanel(); }
        }

        string BuildClipboardText()
        {
            if (_results.Count == 1) return _results[0].Url;
            var sb = new StringBuilder();
            for (int i = 0; i < _results.Count; i++) { if (i > 0) sb.AppendLine(); sb.AppendLine(_results[i].OrigName); sb.AppendLine(_results[i].Url); }
            return sb.ToString().Trim();
        }

        void OnDeleteUploadedClick(object sender, EventArgs e)
        {
            if (_results.Count == 0) return;
            if (MessageBox.Show("确定撤回删除本次上传的云端文件吗？", "撤回删除", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            _btnDeleteUploaded.Enabled = false;
            var list = new List<UploadResultItem>(_results);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var s3 = new S3Client(_cfg); var keys = new List<string>();
                    foreach (var it in list) { s3.DeleteObject(it.Key, CancellationToken.None); keys.Add(it.Key); }
                    HistoryStore.RemoveKeys(keys);
                    UiInvoke(() => { _results.Clear(); _txtLinks.Text = "已撤回删除。"; _btnCopyLinks.Enabled = false; _btnOpenBrowser.Enabled = false; });
                }
                catch (Exception ex) { UiInvoke(() => { _btnDeleteUploaded.Enabled = true; ModernDialog.Show(this, "删除失败", ex.Message, ModernDialogType.Error); }); }
            });
        }

        void OnPauseResumeClick(object sender, EventArgs e)
        {
            if (!_started || _finished) return;
            _isPaused = !_isPaused;
            if (_isPaused)
            {
                _pauseGate.Reset();
                if (_activeUploadSw != null) _activeUploadSw.Stop();
                _btnPauseResume.Text = "▶ 继续";
                _lblBadge.Text = "⏸ 暂停";
                TaskbarProgress.SetState(Handle, TaskbarState.Paused);
            }
            else
            {
                _pauseGate.Set();
                if (_activeUploadSw != null) _activeUploadSw.Start();
                _btnPauseResume.Text = "⏸ 暂停";
                _lblBadge.Text = "进行中";
                TaskbarProgress.SetState(Handle, TaskbarState.Normal);
            }
        }

        void OnCancelOrCloseClick(object sender, EventArgs e)
        {
            if (!_started || _finished) { Close(); return; }
            if (MessageBox.Show("确定取消任务吗？", "取消", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            _btnCancelClose.Enabled = false; _pauseGate.Set(); if (_cts != null) _cts.Cancel();
        }

        void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            try { if (_autoCloseTimer != null) _autoCloseTimer.Stop(); } catch { }
            if (_started && !_finished)
            {
                if (MessageBox.Show("任务仍在进行，确定中止退出？", "确认", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) { e.Cancel = true; return; }
                _pauseGate.Set(); if (_cts != null) _cts.Cancel();
            }
        }

        void ToggleLogPanel()
        {
            _isExpanded = !_isExpanded; _logPanel.Visible = _isExpanded;
            _btnToggleLog.Text = _isExpanded ? "收起日志 ▲" : "展开日志 ▼";
            int targetH = UiTheme.ScalePx(this, _isExpanded ? ExpandedHeight : CompactHeight);
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            ClientSize = new Size(ClientSize.Width, Math.Min(targetH, Math.Max(260, wa.Height - 60)));
        }

        void SaveAutoClose() { try { _cfg.AutoClose = _chkAutoClose.Checked; _cfg.AutoCloseSec = (int)_numAutoCloseSec.Value; _cfg.Settings.Save(); } catch { } }

        void AppendLog(string msg, Color color)
        {
            string line = string.Format("[{0}] {1}", DateTime.Now.ToString("HH:mm:ss"), msg);
            lock (_logBuffer) { _logBuffer.AppendLine(line); try { File.AppendAllText(_logFilePath, line + Environment.NewLine, Encoding.UTF8); } catch { } }
            UiInvoke(() => { if (_txtLog.IsDisposed) return; _txtLog.SelectionStart = _txtLog.TextLength; _txtLog.SelectionColor = color; _txtLog.AppendText(line + Environment.NewLine); if (_chkAutoScroll.Checked) _txtLog.ScrollToCaret(); });
        }

        void UiInvoke(Action a) { if (IsDisposed || !IsHandleCreated) return; try { if (InvokeRequired) BeginInvoke(a); else a(); } catch { } }
    }
}
