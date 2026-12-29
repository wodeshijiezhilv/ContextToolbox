// LocalTransferForm.cs
// FastCopy 本地极速复制/移动独立前台进度窗（回归原版 FastCopyGUI 的紧凑现代进度体验）
// 特性：
//   1. 紧凑双路径卡片 + 平滑进度条 + 任务栏进度 + 速率/已用/预计剩余三联卡 + 最后一行状态卡
//   2. 折叠式深色日志面板（出错时自动展开定位、支持复制日志与打开日志目录）
//   3. 通过 FASTCOPY_PROGRESS_FILE / FASTCOPY_EVENT_PREFIX 环境变量与后台泳道完全隔离，互不冲突
//   4. 支持暂停/继续/取消、完成后自动关闭倒计时、以及「后台运行」静默收起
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
    internal class LocalTransferForm : Form
    {
        const int FormWidth = 640;
        const int CompactHeight = 358;
        const int ExpandedHeight = 582;

        readonly List<string> _sources;
        readonly string _destDir;
        readonly bool _isMove;
        readonly string _runId;
        readonly string _progressPath;
        readonly string _eventPrefix;
        readonly ToolboxSettings _settings;

        Process _engine;
        readonly System.Windows.Forms.Timer _pollTimer = new System.Windows.Forms.Timer { Interval = 180 };
        System.Windows.Forms.Timer _autoCloseTimer;
        int _autoCloseRemain;

        bool _finished;
        bool _isPaused;
        bool _cancelRequested;
        bool _isExpanded;
        bool _hasAutoExpandedOnError;
        bool _hiddenToBg;
        bool _usingUndoTree;
        string _opUuid, _planPath, _outPath;

        Label _lblTitle, _lblBadge, _lblSourcePath, _lblDestPath;
        SmoothProgressBar _progressBar;
        Label _lblPercent, _lblSizeInfo, _lblFilesInfo;
        Label _valSpeed, _valElapsed, _valEta;
        Label _lblStatusIcon, _lblStatusText;

        Button _btnToggleLog, _btnBgRun, _btnPauseResume, _btnCancelClose;
        CheckBox _chkAutoClose;
        NumericUpDown _numAutoCloseSec;

        Panel _logPanel;
        RichTextBox _txtLog;
        CheckBox _chkAutoScroll;
        readonly StringBuilder _logBuffer = new StringBuilder();
        readonly ToolTip _toolTip = new ToolTip();

        public LocalTransferForm(List<string> sources, string destDir, bool isMove)
        {
            _sources = sources != null ? new List<string>(sources) : new List<string>();
            _destDir = destDir ?? "";
            _isMove = isMove;
            _runId = Guid.NewGuid().ToString("N").Substring(0, 10);
            _progressPath = Path.Combine(AppPaths.AppDataDir, "fg_progress_" + _runId + ".json");
            _eventPrefix = "ContextToolbox_FG_" + _runId + "_";
            _settings = ToolboxSettings.Load();

            InitializeUi();
            Shown += (s, e) => StartEngine();
            FormClosing += OnFormClosing;
        }

        void InitializeUi()
        {
            DoubleBuffered = true;
            UiTheme.ApplyFormBase(this);
            Text = "右键菜单工具箱 — " + (_isMove ? "⚡ 极速移动" : "⚡ 极速复制");
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(FormWidth, CompactHeight);
            TopMost = true;

            // 1. 顶部源与目标卡片
            var headerCard = new Panel { Location = new Point(14, 12), Size = new Size(FormWidth - 28, 76), BackColor = UiTheme.CardBg };
            headerCard.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, headerCard.ClientRectangle, UiTheme.CardBorder, 6);

            _lblTitle = new Label
            {
                Location = new Point(14, 10),
                Size = new Size(440, 22),
                Font = UiTheme.FontBold(10.5F),
                ForeColor = UiTheme.Teal,
                Text = _isMove ? "📦 正在极速移动..." : "🚀 正在极速复制..."
            };
            _lblBadge = new Label
            {
                Location = new Point(FormWidth - 28 - 104, 10),
                Size = new Size(92, 22),
                TextAlign = ContentAlignment.MiddleCenter,
                Font = UiTheme.FontBold(8.5F),
                BackColor = UiTheme.TealSoft,
                ForeColor = UiTheme.Teal,
                Text = "传输中"
            };

            string srcSummary = _sources.Count == 1
                ? _sources[0]
                : (_sources.Count > 1 ? string.Format("{0} 等共 {1} 项", _sources[0], _sources.Count) : "");
            _lblSourcePath = new Label
            {
                Location = new Point(14, 35),
                Size = new Size(FormWidth - 56, 18),
                Font = UiTheme.FontRegular(8.4F),
                ForeColor = UiTheme.TextSub,
                Text = "源：" + FormatUtil.Ellipsis(srcSummary, 64)
            };
            _toolTip.SetToolTip(_lblSourcePath, string.Join(Environment.NewLine, _sources.ToArray()));

            _lblDestPath = new Label
            {
                Location = new Point(14, 53),
                Size = new Size(FormWidth - 56, 18),
                Font = UiTheme.FontRegular(8.4F),
                ForeColor = UiTheme.TextSub,
                Text = "目标：" + FormatUtil.Ellipsis(_destDir, 64)
            };
            _toolTip.SetToolTip(_lblDestPath, _destDir);

            headerCard.Controls.AddRange(new Control[] { _lblTitle, _lblBadge, _lblSourcePath, _lblDestPath });

            // 2. 进度条区域
            _progressBar = new SmoothProgressBar { Location = new Point(14, 98), Size = new Size(FormWidth - 28, 14), Maximum = 1000 };
            _progressBar.SetColors(Color.FromArgb(45, 212, 191), UiTheme.Teal);

            _lblPercent = new Label { Location = new Point(14, 118), Size = new Size(100, 18), Font = UiTheme.FontBold(9F), ForeColor = UiTheme.Teal, Text = "0.0%" };
            _lblSizeInfo = new Label { Location = new Point(120, 118), Size = new Size(310, 18), Font = UiTheme.FontRegular(8.4F), ForeColor = UiTheme.TextSub, Text = "准备中..." };
            _lblFilesInfo = new Label { Location = new Point(440, 118), Size = new Size(FormWidth - 454, 18), Font = UiTheme.FontRegular(8.4F), ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleRight, Text = "" };

            // 3. 三联统计卡片
            int cardW = (FormWidth - 28 - 16) / 3;
            var c1 = BuildStatCard(14, 142, cardW, 54, "⚡ 传输速度", "--", out _valSpeed);
            var c2 = BuildStatCard(14 + cardW + 8, 142, cardW, 54, "⏱ 已用时间", "0 秒", out _valElapsed);
            var c3 = BuildStatCard(14 + (cardW + 8) * 2, 142, cardW, 54, "⏳ 预计剩余", "计算中...", out _valEta);

            // 4. 当前状态行卡片
            var statusCard = new Panel { Location = new Point(14, 204), Size = new Size(FormWidth - 28, 36), BackColor = UiTheme.CardBg };
            statusCard.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, statusCard.ClientRectangle, UiTheme.CardBorder, 6);
            _lblStatusIcon = new Label { Location = new Point(10, 7), Size = new Size(22, 22), Font = new Font("Segoe UI Symbol", 9.5F), ForeColor = UiTheme.Teal, Text = "▶", TextAlign = ContentAlignment.MiddleCenter };
            _lblStatusText = new Label { Location = new Point(34, 8), Size = new Size(FormWidth - 72, 20), Font = UiTheme.FontRegular(8.8F), ForeColor = UiTheme.TextMain, Text = "正在初始化 FastCopy 多线程磁盘引擎..." };
            statusCard.Controls.AddRange(new Control[] { _lblStatusIcon, _lblStatusText });

            // 5. 自动关闭配置行
            _chkAutoClose = new CheckBox { Location = new Point(16, 250), Size = new Size(134, 22), ForeColor = UiTheme.TextSub, Font = UiTheme.FontRegular(8.4F), Text = "完成后自动关闭", Checked = _settings.AutoClose };
            _numAutoCloseSec = new NumericUpDown { Location = new Point(152, 249), Size = new Size(46, 22), Minimum = 1, Maximum = 60, Value = Math.Max(1, Math.Min(60, _settings.AutoCloseSec)), TextAlign = HorizontalAlignment.Center };
            var lblSec = new Label { Location = new Point(202, 252), Size = new Size(26, 18), ForeColor = UiTheme.TextSub, Font = UiTheme.FontRegular(8.4F), Text = "秒" };
            _chkAutoClose.CheckedChanged += (s, e) =>
            {
                SaveAutoCloseSettings();
                if (!_chkAutoClose.Checked && _autoCloseTimer != null && _autoCloseTimer.Enabled)
                {
                    _autoCloseTimer.Stop();
                    _btnCancelClose.Text = "关闭";
                }
            };
            _numAutoCloseSec.ValueChanged += (s, e) => SaveAutoCloseSettings();

            // 6. 底部按钮栏
            int footY = 282;
            _btnToggleLog = UiTheme.CreateButton("展开日志 ▼", 14, footY, 102, 32, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnToggleLog.Click += (s, e) => ToggleLogPanel();

            _btnBgRun = UiTheme.CreateButton("🫥 后台静默", 124, footY, 102, 32, UiTheme.TealSoft, UiTheme.Teal, false);
            _btnBgRun.Click += OnHideToBgClick;

            _btnPauseResume = UiTheme.CreateButton("⏸ 暂停", FormWidth - 208, footY, 90, 32, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnPauseResume.Click += OnPauseResumeClick;

            _btnCancelClose = UiTheme.CreateButton("取消", FormWidth - 110, footY, 96, 32, UiTheme.DangerSoft, UiTheme.Danger, true);
            _btnCancelClose.Click += OnCancelOrCloseClick;

            // 7. 折叠日志面板
            _logPanel = new Panel { Location = new Point(14, CompactHeight + 4), Size = new Size(FormWidth - 28, ExpandedHeight - CompactHeight - 16), BackColor = UiTheme.CardBg, Visible = false };
            _logPanel.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, _logPanel.ClientRectangle, UiTheme.CardBorder, 6);
            _txtLog = new RichTextBox { Location = new Point(8, 8), Size = new Size(_logPanel.Width - 16, _logPanel.Height - 44), BackColor = UiTheme.LogBg, ForeColor = UiTheme.LogText, BorderStyle = BorderStyle.None, ReadOnly = true, Font = new Font("Consolas", 8.5F), WordWrap = false };
            _chkAutoScroll = new CheckBox { Location = new Point(10, _logPanel.Height - 28), Size = new Size(100, 20), Text = "自动滚动", Checked = true, ForeColor = UiTheme.TextSub };
            var btnCopyLog = UiTheme.CreateButton("复制日志", _logPanel.Width - 202, _logPanel.Height - 31, 88, 24, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnCopyLog.Click += (s, e) => { if (UiTheme.CopyTextSafe(_logBuffer.ToString())) btnCopyLog.Text = "✔ 已复制"; };
            var btnOpenLogDir = UiTheme.CreateButton("日志目录", _logPanel.Width - 106, _logPanel.Height - 31, 96, 24, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnOpenLogDir.Click += (s, e) => { try { Directory.CreateDirectory(AppPaths.FastCopyDataDir); Process.Start("explorer.exe", Path.Combine(AppPaths.FastCopyDataDir, "logs")); } catch { } };
            _logPanel.Controls.AddRange(new Control[] { _txtLog, _chkAutoScroll, btnCopyLog, btnOpenLogDir });

            Controls.AddRange(new Control[]
            {
                headerCard, _progressBar, _lblPercent, _lblSizeInfo, _lblFilesInfo,
                c1, c2, c3, statusCard,
                _chkAutoClose, _numAutoCloseSec, lblSec,
                _btnToggleLog, _btnBgRun, _btnPauseResume, _btnCancelClose,
                _logPanel
            });

            _pollTimer.Tick += (s, e) => PollProgress();
        }

        Panel BuildStatCard(int x, int y, int w, int h, string title, string val, out Label valLbl)
        {
            var pnl = new Panel { Location = new Point(x, y), Size = new Size(w, h), BackColor = UiTheme.CardBg };
            pnl.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, pnl.ClientRectangle, UiTheme.CardBorder, 6);
            var lblT = new Label { Location = new Point(10, 6), Size = new Size(w - 20, 16), Font = UiTheme.FontRegular(8F), ForeColor = UiTheme.TextSub, Text = title };
            valLbl = new Label { Location = new Point(10, 24), Size = new Size(w - 20, 22), Font = UiTheme.FontBold(10.5F), ForeColor = UiTheme.TextMain, Text = val };
            pnl.Controls.AddRange(new Control[] { lblT, valLbl });
            return pnl;
        }

        void StartEngine()
        {
            string exe = AppPaths.FastCopyEngineExe;
            if (!File.Exists(exe))
            {
                AppendLog("未找到核心引擎：" + exe, Color.Salmon);
                OnFinished(1);
                return;
            }
            if (_sources.Count == 0 || string.IsNullOrEmpty(_destDir))
            {
                AppendLog("源或目标路径为空。", Color.Salmon);
                OnFinished(1);
                return;
            }

            var args = new List<string>();
            var prep = DaemonClient.SendRequest(new DaemonCommand
            {
                Action = "prepare_local_op",
                Kind = _isMove ? "move" : "copy",
                Files = _sources,
                DestDir = _destDir,
                SourceTag = "context_menu"
            }, true);

            if (prep != null && prep.Available)
            {
                if (!prep.Ok)
                {
                    AppendLog("准备撤销树计划失败：" + (prep.Message ?? "未知错误"), Color.Salmon);
                    OnFinished(1);
                    return;
                }
                _usingUndoTree = true;
                _opUuid = prep.OpUuid;
                _planPath = prep.PlanPath;
                _outPath = prep.OutPath;
                args.Add("--plan-manifest");
                args.Add(_planPath);
                args.Add("--out-manifest");
                args.Add(_outPath);
            }
            else
            {
                args.Add(_isMove ? "move" : "copy");
                args.AddRange(_sources);
                args.Add(_destDir);
            }

            var psi = new ProcessStartInfo(exe, FastCopyBridge.JoinArgs(args))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            psi.EnvironmentVariables["FASTCOPY_PROGRESS_FILE"] = _progressPath;
            psi.EnvironmentVariables["FASTCOPY_EVENT_PREFIX"] = _eventPrefix;

            try
            {
                _engine = new Process { StartInfo = psi, EnableRaisingEvents = true };
                _engine.OutputDataReceived += (s, e) =>
                {
                    if (e.Data == null) return;
                    string clean = FastCopyBridge.CleanText(e.Data);
                    if (!string.IsNullOrEmpty(clean)) AppendLog(clean, UiTheme.LogText);
                };
                _engine.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data == null) return;
                    string clean = FastCopyBridge.CleanText(e.Data);
                    if (!string.IsNullOrEmpty(clean)) AppendLog("[ERR] " + clean, Color.Salmon);
                };
                _engine.Exited += (s, e) =>
                {
                    int code = 1;
                    try { code = _engine.ExitCode; } catch { }
                    UiInvoke(() => OnFinished(code));
                };

                _engine.Start();
                if (_usingUndoTree)
                {
                    int pid = _engine.Id;
                    string opUuid = _opUuid;
                    long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    ThreadPool.QueueUserWorkItem(_ => DaemonClient.SendCommand(new DaemonCommand
                    {
                        Action = "mark_op_running",
                        OpUuid = opUuid,
                        Pid = pid,
                        StartedAt = ts
                    }, false));
                }
                _engine.BeginOutputReadLine();
                _engine.BeginErrorReadLine();
                TaskbarProgress.SetState(Handle, TaskbarState.Normal);
                _pollTimer.Start();
            }
            catch (Exception ex)
            {
                AppendLog("启动引擎失败：" + ex.Message, Color.Salmon);
                OnFinished(1);
            }
        }

        void PollProgress()
        {
            if (_finished) return;
            var snap = FastCopyBridge.ReadProgress(_progressPath);
            if (snap == null) return;

            double frac = -1;
            if (snap.TotalBytes > 0)
                frac = Math.Min(1.0, (double)snap.CopiedBytes / snap.TotalBytes);
            else if (snap.TotalFiles > 0)
                frac = Math.Min(1.0, (double)snap.FilesDone / snap.TotalFiles);

            if (frac < 0)
            {
                _progressBar.IsMarquee = true;
                _lblPercent.Text = "统计中...";
                TaskbarProgress.SetState(Handle, TaskbarState.Indeterminate);
            }
            else
            {
                _progressBar.IsMarquee = false;
                int v = (int)Math.Min(1000, Math.Max(0, frac * 1000));
                _progressBar.Value = v;
                _lblPercent.Text = string.Format("{0:P1}", frac);
                if (!_isPaused)
                {
                    TaskbarProgress.SetState(Handle, TaskbarState.Normal);
                    TaskbarProgress.SetValue(Handle, (ulong)v, 1000);
                }
            }

            _lblSizeInfo.Text = string.Format("{0} / {1}",
                FormatUtil.FormatBytes(snap.CopiedBytes),
                snap.TotalBytes > 0 ? FormatUtil.FormatBytes(snap.TotalBytes) : "--");
            _lblFilesInfo.Text = snap.TotalFiles > 0
                ? string.Format("{0} / {1} 文件", snap.FilesDone, snap.TotalFiles)
                : (snap.FilesDone > 0 ? (snap.FilesDone + " 文件") : "");

            _valSpeed.Text = snap.SpeedBps > 0 ? (FormatUtil.FormatBytes(snap.SpeedBps) + "/s") : "--";
            _valElapsed.Text = FormatUtil.FormatDuration(snap.ElapsedMs / 1000.0);
            _valEta.Text = snap.EtaMs >= 0 ? FormatUtil.FormatDuration(snap.EtaMs / 1000.0) : "--";

            if (!string.IsNullOrEmpty(snap.Error))
                _lblStatusText.Text = snap.Error;
            else if (_isPaused)
                _lblStatusText.Text = "任务已暂停，点击「继续」恢复传输";
            else
                _lblStatusText.Text = string.Format("正在{0}至 {1}", _isMove ? "移动" : "复制", _destDir);
        }

        void OnFinished(int exitCode)
        {
            if (_finished) return;
            _finished = true;
            _pollTimer.Stop();
            PollProgressOnceFinal();

            if (_usingUndoTree && !string.IsNullOrEmpty(_outPath))
            {
                var ingestResp = DaemonClient.SendRequest(new DaemonCommand
                {
                    Action = "ingest_manifest",
                    OpUuid = _opUuid,
                    PlanPath = _planPath,
                    OutPath = _outPath
                }, false);
                if (ingestResp != null && !string.IsNullOrEmpty(ingestResp.Message))
                    AppendLog("[UndoTree] " + ingestResp.Message, ingestResp.Ok ? Color.LightGreen : Color.Khaki);
            }

            _progressBar.IsMarquee = false;
            _btnBgRun.Enabled = false;
            _btnPauseResume.Enabled = false;
            _btnCancelClose.Text = "关闭";

            if (_cancelRequested)
            {
                _lblTitle.Text = "任务已取消";
                _lblTitle.ForeColor = UiTheme.Warning;
                _lblBadge.Text = "已取消";
                _lblBadge.BackColor = UiTheme.WarningSoft;
                _lblBadge.ForeColor = UiTheme.Warning;
                _lblStatusIcon.Text = "■";
                _lblStatusIcon.ForeColor = UiTheme.Warning;
                _lblStatusText.Text = "已由用户取消传输";
                _btnCancelClose.BackColor = UiTheme.BtnNeutral;
                _btnCancelClose.ForeColor = UiTheme.TextMain;
                TaskbarProgress.SetState(Handle, TaskbarState.NoProgress);
                if (_hiddenToBg) Close();
                return;
            }

            if (exitCode == 0)
            {
                _progressBar.SetColors(Color.FromArgb(40, 167, 69), UiTheme.Success);
                _progressBar.Value = 1000;
                _lblPercent.Text = "100.0%";
                _lblPercent.ForeColor = UiTheme.Success;
                _lblTitle.Text = _isMove ? "✔ 极速移动完成！" : "✔ 极速复制完成！";
                _lblTitle.ForeColor = UiTheme.Success;
                _lblBadge.Text = "✔ 已完成";
                _lblBadge.BackColor = UiTheme.SuccessSoft;
                _lblBadge.ForeColor = UiTheme.Success;
                _lblStatusIcon.Text = "✔";
                _lblStatusIcon.ForeColor = UiTheme.Success;
                _lblStatusText.Text = string.Format("已完成全部传输 → {0}", _destDir);
                _btnCancelClose.BackColor = UiTheme.Success;
                _btnCancelClose.ForeColor = Color.White;
                TaskbarProgress.SetState(Handle, TaskbarState.NoProgress);
                try { SystemSounds.Asterisk.Play(); } catch { }

                if (_hiddenToBg)
                {
                    ShowCompletionToast(_isMove ? "✔ 本地极速移动完成" : "✔ 本地极速复制完成", "目标：" + _destDir, ToolTipIcon.Info);
                    Close();
                    return;
                }

                if (_chkAutoClose.Checked)
                {
                    _autoCloseRemain = (int)_numAutoCloseSec.Value;
                    _btnCancelClose.Text = string.Format("关闭 ({0}s)", _autoCloseRemain);
                    _autoCloseTimer = new System.Windows.Forms.Timer { Interval = 1000 };
                    _autoCloseTimer.Tick += (s, e) =>
                    {
                        if (--_autoCloseRemain <= 0) { _autoCloseTimer.Stop(); Close(); }
                        else _btnCancelClose.Text = string.Format("关闭 ({0}s)", _autoCloseRemain);
                    };
                    _autoCloseTimer.Start();
                }
            }
            else
            {
                _progressBar.SetColors(Color.FromArgb(235, 95, 99), UiTheme.Danger);
                _lblTitle.Text = "❌ 传输遇到异常";
                _lblTitle.ForeColor = UiTheme.Danger;
                _lblBadge.Text = "❌ 失败";
                _lblBadge.BackColor = UiTheme.DangerSoft;
                _lblBadge.ForeColor = UiTheme.Danger;
                _lblStatusIcon.Text = "❌";
                _lblStatusIcon.ForeColor = UiTheme.Danger;
                _lblStatusText.Text = "部分或全部文件传输失败，请查看下方日志";
                _btnCancelClose.BackColor = UiTheme.Danger;
                _btnCancelClose.ForeColor = Color.White;
                TaskbarProgress.SetState(Handle, TaskbarState.Error);

                if (_hiddenToBg)
                {
                    _hiddenToBg = false;
                    Show();
                    WindowState = FormWindowState.Normal;
                    Activate();
                }
                if (!_hasAutoExpandedOnError) { _hasAutoExpandedOnError = true; if (!_isExpanded) ToggleLogPanel(); }
            }
        }

        void PollProgressOnceFinal()
        {
            var snap = FastCopyBridge.ReadProgress(_progressPath);
            if (snap == null) return;
            _valSpeed.Text = snap.SpeedBps > 0 ? (FormatUtil.FormatBytes(snap.SpeedBps) + "/s") : _valSpeed.Text;
            _valElapsed.Text = FormatUtil.FormatDuration(snap.ElapsedMs / 1000.0);
            if (snap.TotalBytes > 0)
                _lblSizeInfo.Text = string.Format("{0} / {1}", FormatUtil.FormatBytes(snap.CopiedBytes), FormatUtil.FormatBytes(snap.TotalBytes));
            if (snap.TotalFiles > 0)
                _lblFilesInfo.Text = string.Format("{0} / {1} 文件", snap.FilesDone, snap.TotalFiles);
        }

        void ShowCompletionToast(string title, string body, ToolTipIcon icon)
        {
            try
            {
                using (var ni = new NotifyIcon
                {
                    Icon = UiTheme.GetAppIcon() ?? SystemIcons.Information,
                    Visible = true,
                    BalloonTipTitle = title,
                    BalloonTipText = body,
                    BalloonTipIcon = icon
                })
                {
                    ni.ShowBalloonTip(3500);
                    System.Threading.Thread.Sleep(350);
                }
            }
            catch { }
        }

        void OnHideToBgClick(object sender, EventArgs e)
        {
            if (_finished) return;
            _hiddenToBg = true;
            ShowInTaskbar = false;
            Hide();
        }

        void OnPauseResumeClick(object sender, EventArgs e)
        {
            if (_finished) return;
            _isPaused = !_isPaused;
            if (_isPaused)
            {
                FastCopyBridge.PauseEngine(_eventPrefix);
                _btnPauseResume.Text = "▶ 继续";
                _lblBadge.Text = "⏸ 暂停";
                _lblBadge.BackColor = UiTheme.WarningSoft;
                _lblBadge.ForeColor = UiTheme.Warning;
                TaskbarProgress.SetState(Handle, TaskbarState.Paused);
            }
            else
            {
                FastCopyBridge.ResumeEngine(_eventPrefix);
                _btnPauseResume.Text = "⏸ 暂停";
                _lblBadge.Text = "传输中";
                _lblBadge.BackColor = UiTheme.TealSoft;
                _lblBadge.ForeColor = UiTheme.Teal;
                TaskbarProgress.SetState(Handle, TaskbarState.Normal);
            }
        }

        void OnCancelOrCloseClick(object sender, EventArgs e)
        {
            if (_finished) { Close(); return; }
            if (MessageBox.Show("确定取消本次本地极速传输吗？", "取消确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            _cancelRequested = true;
            _btnCancelClose.Enabled = false;
            FastCopyBridge.CancelEngine(_eventPrefix);
        }

        void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            try { if (_autoCloseTimer != null) _autoCloseTimer.Stop(); } catch { }
            try { _pollTimer.Stop(); } catch { }
            if (!_finished && !_cancelRequested)
            {
                if (MessageBox.Show("传输仍在进行，点「是」取消任务并关闭；若想后台继续完成，请点「否」并使用「后台静默」。",
                    "确认中止", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
                _cancelRequested = true;
                FastCopyBridge.CancelEngine(_eventPrefix);
            }
            try { if (File.Exists(_progressPath)) File.Delete(_progressPath); } catch { }
        }

        void ToggleLogPanel()
        {
            _isExpanded = !_isExpanded;
            _logPanel.Visible = _isExpanded;
            _btnToggleLog.Text = _isExpanded ? "收起日志 ▲" : "展开日志 ▼";
            int targetH = UiTheme.ScalePx(this, _isExpanded ? ExpandedHeight : CompactHeight);
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            ClientSize = new Size(ClientSize.Width, Math.Min(targetH, Math.Max(260, wa.Height - 60)));
        }

        void SaveAutoCloseSettings()
        {
            try
            {
                var s = ToolboxSettings.Load();
                s.AutoClose = _chkAutoClose.Checked;
                s.AutoCloseSec = (int)_numAutoCloseSec.Value;
                s.Save();
            }
            catch { }
        }

        void AppendLog(string msg, Color color)
        {
            string line = string.Format("[{0}] {1}", DateTime.Now.ToString("HH:mm:ss"), msg);
            lock (_logBuffer) _logBuffer.AppendLine(line);
            UiInvoke(() =>
            {
                if (_txtLog.IsDisposed) return;
                _txtLog.SelectionStart = _txtLog.TextLength;
                _txtLog.SelectionColor = color;
                _txtLog.AppendText(line + Environment.NewLine);
                if (_chkAutoScroll.Checked) _txtLog.ScrollToCaret();
            });
        }

        void UiInvoke(Action act)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { if (InvokeRequired) BeginInvoke(act); else act(); } catch { }
        }
    }
}
