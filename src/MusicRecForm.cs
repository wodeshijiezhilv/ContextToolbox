// MusicRecForm.cs
// 听歌识曲浮窗与历史记录查询窗（默认系统声卡内录，自动回退麦克风；支持网易云 + Shazam 双引擎并发与右键音视频文件识别）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace ContextToolbox
{
    internal class AudioSourceChoice
    {
        public AudioSourceMode Mode;
        public string DeviceId;
        public string Display;
        public override string ToString() { return Display; }
    }

    internal class MusicRecForm : Form
    {
        readonly string _initialFilePath;
        AppConfig _cfg;
        ProxyHubConfig _hubCfg;
        WasapiRecorder _recorder;
        CancellationTokenSource _sessionCts;
        readonly object _tempLock = new object();
        readonly List<string> _tempWavs = new List<string>();
        ToolTip _tips;

        // UI Controls
        ComboBox _cboSource;
        Label _lblNcmBadge, _lblShazamBadge;
        Panel _levelBg, _levelFill;
        Label _lblTimer, _lblStatus;
        Panel _missingCard;
        Panel _resultCard;
        PictureBox _picCover;
        Label _lblTrackTitle, _lblTrackMeta, _lblTrackDetail;
        Button _btnViewNcm, _btnViewShazam;
        Button _btnCopy, _btnOpenNcm, _btnOpenShazam, _btnSearchKugou, _btnSearchQQ;
        Button _btnSearchYouTube, _btnSearchYTMusic, _btnSearchBili, _btnSearchDouyin, _btnSearchSpotify, _btnSearchApple;
        Button _btnRetry, _btnAction, _btnClose;

        // Session State
        bool _isRunning;
        bool _inFileMode;
        double _fileTotalSec = -1;
        double _lastFileOffsetSec;
        int _checkpointIndex;
        int _recQueryInFlight;
        long _sessionGen;
        MusicRecResponseDto _lastResp;
        MusicRecTrackDto _activeTrack;
        string _activeEngineName = "";
        bool _historySavedForSession;
        bool _shazamBlockedThisSession;
        string _currentSourceType = "loopback";
        string _currentSourceLabel = "";

        public MusicRecForm(string filePath)
        {
            _initialFilePath = string.IsNullOrEmpty(filePath) ? null : filePath.Trim();
            _inFileMode = !string.IsNullOrEmpty(_initialFilePath) && File.Exists(_initialFilePath);
            _cfg = AppConfig.LoadUnified();
            _hubCfg = ProxyHubConfig.Load();
            _tips = new ToolTip { InitialDelay = 200, ReshowDelay = 100 };

            MusicRecService.CleanupStaleTempFiles();
            InitializeUi();
            PopulateSources();

            Shown += (s, e) =>
            {
                if (CheckEngineReady())
                {
                    if (_inFileMode) StartFileRecognition(_initialFilePath, null);
                    else StartLiveRecognition();
                }
            };
            FormClosing += (s, e) =>
            {
                CancelActiveSession();
                if (_recorder != null) { _recorder.Dispose(); _recorder = null; }
                CleanupAllTempWavs();
                if (_tips != null) { _tips.Dispose(); _tips = null; }
            };
        }

        void InitializeUi()
        {
            UiTheme.ApplyFormBase(this);
            Text = _inFileMode
                ? ("🎵 听歌识曲 — " + Path.GetFileName(_initialFilePath))
                : "🎵 听歌识曲（网易云 + Shazam）";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(572, 434);

            // Header bar
            var header = new Panel { Location = new Point(0, 0), Size = new Size(572, 48), BackColor = Color.White };
            header.Paint += (s, e) => { using (var pen = new Pen(UiTheme.CardBorder)) e.Graphics.DrawLine(pen, 0, 47, 572, 47); };

            var lblTitle = new Label
            {
                Location = new Point(16, 12), Size = new Size(360, 24),
                Font = UiTheme.FontBold(11F), ForeColor = UiTheme.Primary,
                Text = _inFileMode ? "🎵 文件识曲 / 识别 BGM" : "🎵 听歌识曲（默认声卡内录）"
            };
            var btnHist = UiTheme.CreateButton("📜 历史", 404, 10, 74, 28, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnHist.Click += (s, e) => { using (var h = new MusicRecHistoryForm()) h.ShowDialog(this); };
            var btnCfg = UiTheme.CreateButton("⚙ 设置", 484, 10, 72, 28, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnCfg.Click += (s, e) =>
            {
                using (var dlg = new SettingsForm(_cfg, 4))
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK && dlg.SavedConfig != null)
                        _cfg = dlg.SavedConfig;
                    else
                        _cfg = AppConfig.LoadUnified();
                    _hubCfg = ProxyHubConfig.Load();
                }
            };
            header.Controls.AddRange(new Control[] { lblTitle, btnHist, btnCfg });

            // Source & Engine Status Bar
            var lblSrc = new Label { Location = new Point(16, 61), Size = new Size(44, 22), Text = "音源:", ForeColor = UiTheme.TextSub, TextAlign = ContentAlignment.MiddleLeft };
            _cboSource = new ComboBox { Location = new Point(60, 59), Size = new Size(312, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            if (_inFileMode)
            {
                _cboSource.Items.Add("文件: " + FormatUtil.Ellipsis(Path.GetFileName(_initialFilePath), 34));
                _cboSource.SelectedIndex = 0;
                _cboSource.Enabled = false;
            }

            _lblNcmBadge = CreateEngineBadge("网易云 ○", 384, 59, 82);
            _lblNcmBadge.Click += (s, e) => ShowEngineErrorDialog("netease", "网易云音乐");
            _lblShazamBadge = CreateEngineBadge("Shazam ○", 472, 59, 84);
            _lblShazamBadge.Click += (s, e) => ShowEngineErrorDialog("shazam", "Shazam");

            // Live Meter & Status
            _levelBg = new Panel { Location = new Point(16, 94), Size = new Size(424, 12), BackColor = Color.FromArgb(228, 232, 238) };
            _levelFill = new Panel { Location = new Point(0, 0), Size = new Size(0, 12), BackColor = UiTheme.Teal };
            _levelBg.Controls.Add(_levelFill);

            _lblTimer = new Label
            {
                Location = new Point(448, 91), Size = new Size(108, 18),
                Font = UiTheme.FontRegular(8.4F), ForeColor = UiTheme.TextSub,
                TextAlign = ContentAlignment.MiddleRight, Text = "就绪"
            };

            _lblStatus = new Label
            {
                Location = new Point(16, 112), Size = new Size(540, 22),
                Font = UiTheme.FontRegular(8.8F), ForeColor = UiTheme.Primary,
                Text = "准备就绪。"
            };

            // Missing Engine Warning Card
            _missingCard = new Panel
            {
                Location = new Point(16, 140), Size = new Size(540, 228),
                BackColor = UiTheme.WarningSoft, Visible = false
            };
            _missingCard.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, _missingCard.ClientRectangle, Color.FromArgb(234, 179, 8), 6);
            var lblMissH = new Label
            {
                Location = new Point(18, 28), Size = new Size(504, 24),
                Font = UiTheme.FontBold(10.5F), ForeColor = UiTheme.Warning,
                Text = "尚未安装识曲侧车引擎（MusicRecEngine.exe）"
            };
            var lblMissB = new Label
            {
                Location = new Point(18, 60), Size = new Size(504, 58),
                Font = UiTheme.FontRegular(9F), ForeColor = UiTheme.TextMain,
                Text = "该引擎为纯 Go 单文件可选模块（无 Python / 无 WASM 依赖，约 8–10 MB），\r\n需放置于 modules\\music_rec\\MusicRecEngine.exe。点击下方按钮前往资源下载中心安装。"
            };
            var btnOpenRes = UiTheme.CreateButton("📦 打开资源下载中心安装引擎", 18, 128, 220, 34, UiTheme.Primary, Color.White, true);
            btnOpenRes.Click += (s, e) =>
            {
                try { Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--proxy-hub") { UseShellExecute = false }); } catch { }
            };
            var btnReCheck = UiTheme.CreateButton("🔄 我已安装，重新检测", 250, 128, 160, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnReCheck.Click += (s, e) =>
            {
                if (CheckEngineReady())
                {
                    if (_inFileMode) StartFileRecognition(_initialFilePath, null);
                    else StartLiveRecognition();
                }
            };
            _missingCard.Controls.AddRange(new Control[] { lblMissH, lblMissB, btnOpenRes, btnReCheck });

            // Result Card
            _resultCard = new Panel
            {
                Location = new Point(16, 140), Size = new Size(540, 228),
                BackColor = UiTheme.CardBg
            };
            _resultCard.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, _resultCard.ClientRectangle, UiTheme.CardBorder, 6);

            _picCover = new PictureBox
            {
                Location = new Point(16, 18), Size = new Size(76, 76),
                BackColor = Color.FromArgb(240, 243, 247),
                SizeMode = PictureBoxSizeMode.Zoom, BorderStyle = BorderStyle.FixedSingle
            };

            _lblTrackTitle = new Label
            {
                Location = new Point(106, 16), Size = new Size(300, 26),
                Font = UiTheme.FontBold(12F), ForeColor = UiTheme.TextMain,
                Text = "等待识别结果…"
            };
            _btnViewNcm = UiTheme.CreateButton("网易云", 412, 16, 56, 24, UiTheme.PrimarySoft, UiTheme.Primary, true);
            _btnViewNcm.Font = UiTheme.FontBold(7.8F);
            _btnViewNcm.Visible = false;
            _btnViewNcm.Click += (s, e) => SwitchDisplayedEngine("netease");
            _btnViewShazam = UiTheme.CreateButton("Shazam", 472, 16, 56, 24, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnViewShazam.Font = UiTheme.FontRegular(7.8F);
            _btnViewShazam.Visible = false;
            _btnViewShazam.Click += (s, e) => SwitchDisplayedEngine("shazam");

            _lblTrackMeta = new Label
            {
                Location = new Point(106, 46), Size = new Size(418, 22),
                Font = UiTheme.FontRegular(9.4F), ForeColor = UiTheme.TextMain,
                Text = "播放音乐或选择音视频文件，将同时匹配网易云与 Shazam 曲库。"
            };
            _lblTrackDetail = new Label
            {
                Location = new Point(106, 72), Size = new Size(418, 20),
                Font = UiTheme.FontRegular(8.3F), ForeColor = UiTheme.TextSub,
                Text = "隐私说明：仅在本地提取声学指纹上传，临时音频识别完毕立即删除。"
            };

            // Action Buttons inside Result Card (Row 1: Copy + Direct/Domestic; Row 2: Global & Video Platforms)
            _btnCopy = UiTheme.CreateButton("📋 复制歌名", 16, 110, 96, 30, UiTheme.Primary, Color.White, true);
            _btnCopy.Enabled = false;
            _btnCopy.Click += (s, e) =>
            {
                if (_activeTrack == null) return;
                string txt = MusicRecService.FormatTrackCopyText(_activeTrack);
                if (UiTheme.CopyTextSafe(txt)) { _lblStatus.ForeColor = UiTheme.Success; _lblStatus.Text = "✔ 已复制：" + txt; }
            };
            _btnOpenNcm = UiTheme.CreateButton("网易云", 118, 110, 94, 30, UiTheme.DangerSoft, UiTheme.Danger, true);
            _btnOpenNcm.Enabled = false;
            _btnOpenNcm.Click += (s, e) => OpenUrl(GetNetEaseOpenUrl());

            _btnOpenShazam = UiTheme.CreateButton("Shazam", 218, 110, 94, 30, UiTheme.PrimarySoft, UiTheme.Primary, true);
            _btnOpenShazam.Enabled = false;
            _btnOpenShazam.Click += (s, e) => OpenUrl(GetShazamOpenUrl());

            _btnSearchKugou = UiTheme.CreateButton("酷狗搜索", 318, 110, 94, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnSearchKugou.Enabled = false;
            _btnSearchKugou.Click += (s, e) => { if (_activeTrack != null) OpenUrl(MusicRecService.BuildKugouSearchUrl(_activeTrack.Artist, _activeTrack.Title)); };

            _btnSearchQQ = UiTheme.CreateButton("QQ音乐", 418, 110, 106, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnSearchQQ.Enabled = false;
            _btnSearchQQ.Click += (s, e) => { if (_activeTrack != null) OpenUrl(MusicRecService.BuildQQMusicSearchUrl(_activeTrack.Artist, _activeTrack.Title)); };

            _btnSearchYouTube = UiTheme.CreateButton("YouTube", 16, 148, 78, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnSearchYouTube.Enabled = false;
            _btnSearchYouTube.Click += (s, e) => { if (_activeTrack != null) OpenUrl(MusicRecService.BuildYouTubeSearchUrl(_activeTrack.Artist, _activeTrack.Title)); };

            _btnSearchYTMusic = UiTheme.CreateButton("YT Music", 100, 148, 80, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnSearchYTMusic.Enabled = false;
            _btnSearchYTMusic.Click += (s, e) => { if (_activeTrack != null) OpenUrl(MusicRecService.BuildYouTubeMusicSearchUrl(_activeTrack.Artist, _activeTrack.Title)); };

            _btnSearchBili = UiTheme.CreateButton("哔哩哔哩", 186, 148, 78, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnSearchBili.Enabled = false;
            _btnSearchBili.Click += (s, e) => { if (_activeTrack != null) OpenUrl(MusicRecService.BuildBilibiliSearchUrl(_activeTrack.Artist, _activeTrack.Title)); };

            _btnSearchDouyin = UiTheme.CreateButton("抖音", 270, 148, 66, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnSearchDouyin.Enabled = false;
            _btnSearchDouyin.Click += (s, e) => { if (_activeTrack != null) OpenUrl(MusicRecService.BuildDouyinSearchUrl(_activeTrack.Artist, _activeTrack.Title)); };

            _btnSearchSpotify = UiTheme.CreateButton("Spotify", 342, 148, 76, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnSearchSpotify.Enabled = false;
            _btnSearchSpotify.Click += (s, e) => { if (_activeTrack != null) OpenUrl(MusicRecService.BuildSpotifySearchUrl(_activeTrack.Artist, _activeTrack.Title)); };

            _btnSearchApple = UiTheme.CreateButton("Apple Music", 424, 148, 100, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnSearchApple.Enabled = false;
            _btnSearchApple.Click += (s, e) => { if (_activeTrack != null) OpenUrl(MusicRecService.BuildAppleMusicSearchUrl(_activeTrack.Artist, _activeTrack.Title)); };

            var lblDisclaimer = new Label
            {
                Location = new Point(16, 192), Size = new Size(508, 20),
                Font = UiTheme.FontRegular(7.8F), ForeColor = UiTheme.TextSub,
                Text = "提示：切换上方「网易云 / Shazam」结果后，各平台搜索按钮将同步按当前歌名与歌手检索。"
            };

            _resultCard.Controls.AddRange(new Control[]
            {
                _picCover, _lblTrackTitle, _btnViewNcm, _btnViewShazam, _lblTrackMeta, _lblTrackDetail,
                _btnCopy, _btnOpenNcm, _btnOpenShazam, _btnSearchKugou, _btnSearchQQ,
                _btnSearchYouTube, _btnSearchYTMusic, _btnSearchBili, _btnSearchDouyin, _btnSearchSpotify, _btnSearchApple,
                lblDisclaimer
            });

            // Footer Bar
            _btnRetry = UiTheme.CreateButton(_inFileMode ? "🔄 换时段重试 (+30s)" : "🔄 重新录制识别", 16, 382, 168, 34, UiTheme.TealSoft, UiTheme.Teal, true);
            _btnRetry.Click += OnRetryClick;

            _btnAction = UiTheme.CreateButton("⏹ 停止", 364, 382, 96, 34, UiTheme.DangerSoft, UiTheme.Danger, true);
            _btnAction.Click += (s, e) =>
            {
                if (_isRunning)
                {
                    CancelActiveSession();
                    SetStatus("已停止。", UiTheme.TextSub);
                }
                else if (CheckEngineReady())
                {
                    if (_inFileMode) StartFileRecognition(_initialFilePath, _lastFileOffsetSec);
                    else StartLiveRecognition();
                }
            };

            _btnClose = UiTheme.CreateButton("关闭", 468, 382, 88, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnClose.Click += (s, e) => Close();

            Controls.AddRange(new Control[]
            {
                header, lblSrc, _cboSource, _lblNcmBadge, _lblShazamBadge,
                _levelBg, _lblTimer, _lblStatus, _missingCard, _resultCard,
                _btnRetry, _btnAction, _btnClose
            });
        }

        Label CreateEngineBadge(string text, int x, int y, int w)
        {
            return new Label
            {
                Location = new Point(x, y), Size = new Size(w, 24),
                Text = text, TextAlign = ContentAlignment.MiddleCenter,
                Font = UiTheme.FontBold(8.1F),
                BackColor = UiTheme.BtnNeutral, ForeColor = UiTheme.TextSub,
                BorderStyle = BorderStyle.FixedSingle,
                Cursor = Cursors.Hand
            };
        }

        void ShowEngineErrorDialog(string engineKey, string displayName)
        {
            if (_lastResp == null) return;
            var r = _lastResp.GetEngine(engineKey);
            if (r == null) return;
            if (r.Status == "error" || r.Status == "timeout")
            {
                string detail = string.Format("引擎：{0}\n状态：{1}\n耗时：{2} ms\n\n错误详情：\n{3}",
                    displayName, r.Status, r.DurationMs, string.IsNullOrEmpty(r.Error) ? "（无详细报错）" : r.Error);
                ModernDialog.Show(this, displayName + " 诊断详情", detail, ModernDialogType.Warning, detail);
            }
            else if (r.Status == "matched" && r.Track != null)
            {
                SwitchDisplayedEngine(engineKey);
            }
        }

        void PopulateSources()
        {
            if (_inFileMode) return;
            _cboSource.Items.Clear();
            int defaultLoopIdx = _cboSource.Items.Add(new AudioSourceChoice
            {
                Mode = AudioSourceMode.LoopbackOnly,
                DeviceId = "",
                Display = "系统声卡内录（跟随当前播放输出 · 推荐）"
            });
            _cboSource.Items.Add(new AudioSourceChoice
            {
                Mode = AudioSourceMode.AutoLoopbackFirst,
                DeviceId = "",
                Display = "自动切换（声卡内录 → 无声切麦克风）"
            });

            var devices = WasapiRecorder.EnumerateDevices();
            int selIdx = defaultLoopIdx;
            string savedMode = (_cfg.Settings.MusicRecSourceMode ?? "loopback_only").ToLowerInvariant();
            string savedLoopId = _cfg.Settings.MusicRecLoopbackDeviceId ?? "";
            string savedMicId = _cfg.Settings.MusicRecMicDeviceId ?? "";

            if (savedMode == "auto") selIdx = 1;

            foreach (var d in devices)
            {
                int idx = _cboSource.Items.Add(new AudioSourceChoice
                {
                    Mode = d.IsLoopback ? AudioSourceMode.LoopbackOnly : AudioSourceMode.MicOnly,
                    DeviceId = d.Id,
                    Display = d.ToString()
                });
                if (savedMode == "loopback_only" && !string.IsNullOrEmpty(savedLoopId) && d.IsLoopback && d.Id == savedLoopId)
                    selIdx = idx;
                else if (savedMode == "mic_only" && !d.IsLoopback && ((string.IsNullOrEmpty(savedMicId) && d.IsDefault) || d.Id == savedMicId))
                    selIdx = idx;
            }
            _cboSource.SelectedIndex = selIdx;
        }

        bool CheckEngineReady()
        {
            string exe = MusicRecService.FindEngineExe();
            bool ok = !string.IsNullOrEmpty(exe) && File.Exists(exe);
            _missingCard.Visible = !ok;
            _resultCard.Visible = ok;
            _btnRetry.Enabled = ok;
            _btnAction.Enabled = ok;
            if (!ok)
            {
                SetStatus("请先安装识曲引擎 MusicRecEngine.exe。", UiTheme.Warning);
                SetEngineBadge(_lblNcmBadge, "网易云 ?", UiTheme.BtnNeutral, UiTheme.TextSub, "未安装引擎");
                SetEngineBadge(_lblShazamBadge, "Shazam ?", UiTheme.BtnNeutral, UiTheme.TextSub, "未安装引擎");
            }
            return ok;
        }

        void SetEngineBadge(Label lbl, string text, Color bg, Color fg, string tip)
        {
            UiInvoke(() =>
            {
                if (lbl == null || lbl.IsDisposed) return;
                lbl.Text = text;
                lbl.BackColor = bg;
                lbl.ForeColor = fg;
                if (_tips != null && tip != null) _tips.SetToolTip(lbl, tip);
            });
        }

        void ResetBadgesForMode(string mode)
        {
            bool useNcm = (mode != "shazam_only");
            bool useSz = (mode != "ncm_only");
            SetEngineBadge(_lblNcmBadge, useNcm ? "网易云 …" : "网易云 关", useNcm ? UiTheme.PrimarySoft : UiTheme.BtnNeutral, useNcm ? UiTheme.Primary : UiTheme.TextSub, useNcm ? "等待查询" : "已禁用");
            SetEngineBadge(_lblShazamBadge, useSz ? "Shazam …" : "Shazam 关", useSz ? UiTheme.PrimarySoft : UiTheme.BtnNeutral, useSz ? UiTheme.Primary : UiTheme.TextSub, useSz ? "等待查询" : "已禁用");
        }

        void SetStatus(string text, Color color)
        {
            UiInvoke(() =>
            {
                if (IsDisposed) return;
                _lblStatus.ForeColor = color;
                _lblStatus.Text = text;
            });
        }

        void ResetResultView(string hint)
        {
            _lastResp = null;
            _activeTrack = null;
            _activeEngineName = "";
            _historySavedForSession = false;
            _lblTrackTitle.Text = "正在识曲…";
            _lblTrackMeta.Text = hint;
            _lblTrackDetail.Text = "同时匹配网易云音乐（直连）与 Shazam（直连优先/代理兜底）。";
            _btnViewNcm.Visible = false;
            _btnViewShazam.Visible = false;
            if (_picCover.Image != null) { var old = _picCover.Image; _picCover.Image = null; old.Dispose(); }
            SetActionButtonsEnabled(false);
        }

        void SetActionButtonsEnabled(bool enabled)
        {
            _btnCopy.Enabled = enabled;
            _btnOpenNcm.Enabled = enabled;
            _btnOpenShazam.Enabled = enabled;
            _btnSearchKugou.Enabled = enabled;
            _btnSearchQQ.Enabled = enabled;
            _btnSearchYouTube.Enabled = enabled;
            _btnSearchYTMusic.Enabled = enabled;
            _btnSearchBili.Enabled = enabled;
            _btnSearchDouyin.Enabled = enabled;
            _btnSearchSpotify.Enabled = enabled;
            _btnSearchApple.Enabled = enabled;
        }

        void StartLiveRecognition()
        {
            CancelActiveSession();
            long gen = Interlocked.Increment(ref _sessionGen);
            _checkpointIndex = 0;
            _recQueryInFlight = 0;
            _shazamBlockedThisSession = false;
            _sessionCts = new CancellationTokenSource();
            var ct = _sessionCts.Token;

            var choice = _cboSource.SelectedItem as AudioSourceChoice;
            AudioSourceMode srcMode = choice != null ? choice.Mode : AudioSourceMode.AutoLoopbackFirst;
            string prefLoop = (choice != null && choice.Mode == AudioSourceMode.LoopbackOnly) ? choice.DeviceId : _cfg.Settings.MusicRecLoopbackDeviceId;
            string prefMic = (choice != null && choice.Mode == AudioSourceMode.MicOnly) ? choice.DeviceId : _cfg.Settings.MusicRecMicDeviceId;

            string engMode = _cfg.Settings.MusicRecEngines ?? "both_parallel";
            double maxSec = Math.Max(6, Math.Min(15, _cfg.Settings.MusicRecMaxSec > 0 ? _cfg.Settings.MusicRecMaxSec : 15));
            double silSec = _cfg.Settings.MusicRecSilenceFallbackSec > 0 ? _cfg.Settings.MusicRecSilenceFallbackSec : 2.0;

            _isRunning = true;
            _btnAction.Text = "⏹ 停止";
            _btnAction.BackColor = UiTheme.DangerSoft;
            _btnAction.ForeColor = UiTheme.Danger;
            _cboSource.Enabled = false;
            ResetResultView("正在监听音源，将在 6s / 12s / 15s 自动提交识别。");
            ResetBadgesForMode(engMode);

            if (_recorder == null)
            {
                _recorder = new WasapiRecorder();
                _recorder.OnStatus += msg => SetStatus(msg, UiTheme.Primary);
                _recorder.OnProgress += OnRecorderProgress;
                _recorder.OnCompleted += OnRecorderCompleted;
            }

            _recorder.Start(srcMode, prefLoop, prefMic, _cfg.Settings.MusicRecAutoFallbackMic, silSec, maxSec);
        }

        void OnRecorderProgress(AudioCaptureEventArgs ev)
        {
            long gen = Interlocked.Read(ref _sessionGen);
            _currentSourceType = ev.IsLoopback ? "loopback" : "mic";
            _currentSourceLabel = ev.DeviceName ?? "";
            double maxSec = Math.Max(6, Math.Min(15, _cfg.Settings.MusicRecMaxSec > 0 ? _cfg.Settings.MusicRecMaxSec : 15));

            UiInvoke(() =>
            {
                if (IsDisposed || gen != Interlocked.Read(ref _sessionGen)) return;
                int w = (int)Math.Round(_levelBg.Width * ev.LevelNormalized);
                _levelFill.Width = Math.Max(0, Math.Min(_levelBg.Width, w));
                _levelFill.BackColor = ev.IsLoopback ? UiTheme.Teal : UiTheme.Primary;
                _lblTimer.Text = string.Format("{0:F1}s / {1:F0}s", Math.Min(ev.BufferedSec, maxSec), maxSec);
                if (ev.FellBackToMic)
                    _lblStatus.Text = "声卡当前无声，已自动切换至麦克风：" + ev.DeviceName;
            });

            // 渐进式识别检查点：6s / 12s
            double[] checkpoints = new[] { 6.0, 12.0 };
            if (_checkpointIndex < checkpoints.Length
                && ev.BufferedSec >= checkpoints[_checkpointIndex]
                && Interlocked.CompareExchange(ref _recQueryInFlight, 1, 0) == 0)
            {
                int cpIdx = _checkpointIndex;
                _checkpointIndex++;
                string snapWav = MusicRecService.CreateTempWavPath();
                TrackTempWav(snapWav);
                if (_recorder != null && _recorder.WriteWavSnapshot(snapWav))
                {
                    double offsetSnapshot = ev.BufferedSec;
                    SetStatus(string.Format("已采集 {0:F0}s，正在并发识别网易云与 Shazam…", checkpoints[cpIdx]), UiTheme.Primary);
                    FireEngineQueryAsync(gen, snapWav, (long)(offsetSnapshot * 1000), false);
                }
                else
                {
                    MusicRecService.TryDeleteTempWav(snapWav);
                    Interlocked.Exchange(ref _recQueryInFlight, 0);
                }
            }
        }

        void OnRecorderCompleted(bool ok, string err)
        {
            long gen = Interlocked.Read(ref _sessionGen);
            if (gen != Interlocked.Read(ref _sessionGen)) return;
            var cts = _sessionCts;
            if (cts != null && cts.IsCancellationRequested) return;

            if (!ok)
            {
                FinishSessionUi("录制失败：" + (string.IsNullOrEmpty(err) ? "未检测到可用音频" : err), UiTheme.Danger, false);
                return;
            }

            if (_lastResp != null && _lastResp.HasAnyMatch)
            {
                FinishSessionUi(null, UiTheme.Success, true);
                return;
            }

            string finalWav = MusicRecService.CreateTempWavPath();
            TrackTempWav(finalWav);
            if (_recorder != null && _recorder.WriteWavSnapshot(finalWav))
            {
                double dur = _recorder.BufferedDurationSec;
                SetStatus(string.Format("采集完成（{0:F1}s），正在执行最终识别…", dur), UiTheme.Primary);
                FireEngineQueryAsync(gen, finalWav, 0, true);
            }
            else
            {
                MusicRecService.TryDeleteTempWav(finalWav);
                FinishSessionUi("录制的音频过短，请重试。", UiTheme.Warning, false);
            }
        }

        void StartFileRecognition(string filePath, double? explicitOffsetSec)
        {
            CancelActiveSession();
            long gen = Interlocked.Increment(ref _sessionGen);
            _shazamBlockedThisSession = false;
            _sessionCts = new CancellationTokenSource();
            var ct = _sessionCts.Token;

            _currentSourceType = "file";
            _currentSourceLabel = filePath;
            _isRunning = true;
            _btnAction.Text = "⏹ 停止";
            _btnAction.BackColor = UiTheme.DangerSoft;
            _btnAction.ForeColor = UiTheme.Danger;
            _levelFill.Width = 0;
            _lblTimer.Text = "文件模式";

            string engMode = _cfg.Settings.MusicRecEngines ?? "both_parallel";
            ResetResultView("正在调用 FFmpeg 提取音轨片段并识别…");
            ResetBadgesForMode(engMode);
            SetStatus("正在读取音视频文件时长与提取片段…", UiTheme.Primary);

            ThreadPool.QueueUserWorkItem(_ =>
            {
                string wavPath = null;
                try
                {
                    string ff = FfmpegCompressor.FindFfmpeg(_cfg.FfmpegPath);
                    if (string.IsNullOrEmpty(ff))
                        throw new Exception("未找到 ffmpeg.exe，请检查 bin\\ffmpeg.exe 或设置页路径。");

                    if (_fileTotalSec < 0)
                        _fileTotalSec = MusicRecService.ProbeMediaDurationSec(ff, filePath);

                    List<double> offsets;
                    if (explicitOffsetSec.HasValue)
                    {
                        offsets = new List<double> { Math.Max(0, explicitOffsetSec.Value) };
                    }
                    else
                    {
                        offsets = MusicRecService.ComputeSmartOffsets(_fileTotalSec);
                    }

                    MusicRecResponseDto finalResp = null;
                    double usedOffset = 0;
                    for (int i = 0; i < offsets.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        usedOffset = offsets[i];
                        _lastFileOffsetSec = usedOffset;
                        double clipLen = (_fileTotalSec > 0 && _fileTotalSec < 12.0) ? Math.Max(2.0, _fileTotalSec) : 12.0;

                        SetStatus(string.Format("正在提取片段 {0}（时长 {1:F0}s）并识曲…",
                            MusicRecService.FormatOffsetMs((long)(usedOffset * 1000)), clipLen), UiTheme.Primary);

                        wavPath = MusicRecService.ExtractClipToWav(ff, filePath, usedOffset, clipLen, ct);
                        TrackTempWav(wavPath);

                        finalResp = RunConfiguredEngines(wavPath, ct);
                        MusicRecService.TryDeleteTempWav(wavPath);
                        wavPath = null;

                        if (finalResp != null && finalResp.HasAnyMatch) break;
                        if (i + 1 < offsets.Count)
                            SetStatus("该时段未命中，正在自动换时段重试…", UiTheme.Warning);
                    }

                    if (gen != Interlocked.Read(ref _sessionGen) || ct.IsCancellationRequested) return;
                    UiInvoke(() => ApplyResponse(finalResp, (long)(usedOffset * 1000), true));
                }
                catch (OperationCanceledException)
                {
                    if (gen == Interlocked.Read(ref _sessionGen))
                        FinishSessionUi("已取消。", UiTheme.TextSub, false);
                }
                catch (Exception ex)
                {
                    if (gen == Interlocked.Read(ref _sessionGen))
                        FinishSessionUi("文件识曲失败：" + ex.Message, UiTheme.Danger, false);
                }
                finally
                {
                    if (!string.IsNullOrEmpty(wavPath)) MusicRecService.TryDeleteTempWav(wavPath);
                }
            });
        }

        void FireEngineQueryAsync(long gen, string wavPath, long clipOffsetMs, bool isFinalWave)
        {
            var cts = _sessionCts;
            if (cts == null)
            {
                MusicRecService.TryDeleteTempWav(wavPath);
                Interlocked.Exchange(ref _recQueryInFlight, 0);
                return;
            }
            var ct = cts.Token;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var resp = RunConfiguredEngines(wavPath, ct);
                    if (gen != Interlocked.Read(ref _sessionGen) || ct.IsCancellationRequested) return;
                    UiInvoke(() =>
                    {
                        if (resp != null && resp.HasAnyMatch)
                        {
                            if (_recorder != null && _recorder.IsRunning) _recorder.Stop();
                            ApplyResponse(resp, clipOffsetMs, true);
                        }
                        else if (isFinalWave)
                        {
                            ApplyResponse(resp, clipOffsetMs, true);
                        }
                        else
                        {
                            UpdateBadgesFromResponse(resp);
                            SetStatus("前段暂未命中，继续采样等待下一个检查点…", UiTheme.Primary);
                        }
                    });
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (isFinalWave && gen == Interlocked.Read(ref _sessionGen))
                        FinishSessionUi("识曲出错：" + ex.Message, UiTheme.Danger, false);
                }
                finally
                {
                    MusicRecService.TryDeleteTempWav(wavPath);
                    Interlocked.Exchange(ref _recQueryInFlight, 0);
                }
            });
        }

        MusicRecResponseDto RunConfiguredEngines(string wavPath, CancellationToken ct)
        {
            string exe = MusicRecService.FindEngineExe();
            string mode = (_cfg.Settings.MusicRecEngines ?? "both_parallel").ToLowerInvariant();
            string ncmProxy = MusicRecService.ResolveProxyArg(_cfg.Settings.MusicRecNcmUseProxy, _hubCfg);
            string szFallback = MusicRecService.ResolveProxyArg(_cfg.Settings.MusicRecShazamUseProxy, _hubCfg);
            if (string.Equals(szFallback, "direct", StringComparison.OrdinalIgnoreCase)) szFallback = "";

            int szCoolRemain = 0;
            bool szCooling = _shazamBlockedThisSession || MusicRecService.IsEngineCoolingDown("shazam", out szCoolRemain);
            string szCoolMsg = _shazamBlockedThisSession
                ? "本次识别内 Shazam 已触发 429 限流，已自动跳过避免反复撞墙。"
                : string.Format("Shazam 处于限流冷却中（剩余约 {0}s），可稍后重试或切换代理节点。", szCoolRemain);

            MusicRecResponseDto resp;
            if (mode == "ncm_only")
            {
                resp = MusicRecService.RecognizeWav(exe, wavPath, "netease", ncmProxy, "direct", "", 10, ct);
            }
            else if (mode == "shazam_only")
            {
                if (szCooling)
                    return BuildSyntheticSingleEngineError("shazam", szCoolMsg);
                resp = MusicRecService.RecognizeWav(exe, wavPath, "shazam", "direct", "direct", szFallback, 10, ct);
            }
            else if (mode == "ncm_first")
            {
                var r1 = MusicRecService.RecognizeWav(exe, wavPath, "netease", ncmProxy, "direct", "", 10, ct);
                if (r1 != null && r1.HasAnyMatch) return r1;
                if (szCooling)
                {
                    if (r1 != null)
                    {
                        if (r1.Engines == null) r1.Engines = new Dictionary<string, MusicRecEngineResultDto>();
                        r1.Engines["shazam"] = new MusicRecEngineResultDto { Status = "error", Error = szCoolMsg };
                    }
                    return r1;
                }
                var r2 = MusicRecService.RecognizeWav(exe, wavPath, "shazam", "direct", "direct", szFallback, 10, ct);
                if (r1 != null && r1.Engines != null && r2 != null && r2.Engines != null)
                {
                    var ncmRes = r1.GetEngine("netease");
                    if (ncmRes != null) r2.Engines["netease"] = ncmRes;
                }
                resp = r2 ?? r1;
            }
            else
            {
                if (szCooling)
                {
                    resp = MusicRecService.RecognizeWav(exe, wavPath, "netease", ncmProxy, "direct", "", 10, ct);
                    if (resp != null)
                    {
                        if (resp.Engines == null) resp.Engines = new Dictionary<string, MusicRecEngineResultDto>();
                        resp.Engines["shazam"] = new MusicRecEngineResultDto { Status = "error", Error = szCoolMsg };
                    }
                }
                else
                {
                    resp = MusicRecService.RecognizeWav(exe, wavPath, "both", ncmProxy, "direct", szFallback, 10, ct);
                }
            }

            if (resp != null)
            {
                var sr = resp.GetEngine("shazam");
                if (sr != null && sr.Status == "error" && (sr.Error ?? "").IndexOf("429", StringComparison.OrdinalIgnoreCase) >= 0)
                    _shazamBlockedThisSession = true;
            }
            return resp;
        }

        static MusicRecResponseDto BuildSyntheticSingleEngineError(string engine, string err)
        {
            var dict = new Dictionary<string, MusicRecEngineResultDto>();
            dict[engine] = new MusicRecEngineResultDto { Status = "error", Error = err };
            return new MusicRecResponseDto { Ok = false, Engines = dict, Error = err };
        }

        void UpdateBadgesFromResponse(MusicRecResponseDto resp)
        {
            if (resp == null) return;
            UpdateOneBadge(_lblNcmBadge, "网易云", resp.GetEngine("netease"));
            UpdateOneBadge(_lblShazamBadge, "Shazam", resp.GetEngine("shazam"));
        }

        void UpdateOneBadge(Label lbl, string label, MusicRecEngineResultDto r)
        {
            if (r == null || r.Status == "skipped")
            {
                SetEngineBadge(lbl, label + " 关", UiTheme.BtnNeutral, UiTheme.TextSub, "未启用");
                return;
            }
            switch (r.Status)
            {
                case "matched":
                    SetEngineBadge(lbl, label + " ✓", UiTheme.SuccessSoft, UiTheme.Success, string.Format("命中（{0} ms）", r.DurationMs));
                    break;
                case "no_match":
                    SetEngineBadge(lbl, label + " 未中", UiTheme.WarningSoft, UiTheme.Warning, string.Format("无匹配（{0} ms）", r.DurationMs));
                    break;
                case "timeout":
                    SetEngineBadge(lbl, label + " 超时", UiTheme.DangerSoft, UiTheme.Danger, "点击查看详情 · 请求超时：" + (r.Error ?? ""));
                    break;
                default:
                    string errTxt = r.Error ?? "请求失败";
                    if (errTxt.IndexOf("429", StringComparison.OrdinalIgnoreCase) >= 0 || errTxt.Contains("冷却"))
                        SetEngineBadge(lbl, label + " 限流", UiTheme.WarningSoft, UiTheme.Warning, "点击查看详情 · " + errTxt);
                    else
                        SetEngineBadge(lbl, label + " 异常", UiTheme.DangerSoft, UiTheme.Danger, "点击查看详情 · " + errTxt);
                    break;
            }
        }

        void ApplyResponse(MusicRecResponseDto resp, long clipOffsetMs, bool finishSession)
        {
            _lastResp = resp;
            UpdateBadgesFromResponse(resp);

            var ncm = resp != null ? resp.GetEngine("netease") : null;
            var sz = resp != null ? resp.GetEngine("shazam") : null;
            bool hasNcm = ncm != null && ncm.Status == "matched" && ncm.Track != null;
            bool hasSz = sz != null && sz.Status == "matched" && sz.Track != null;

            if (!hasNcm && !hasSz)
            {
                string errMsg = (resp != null && !resp.Ok && !string.IsNullOrEmpty(resp.Error))
                    ? resp.Error
                    : "未能在曲库中匹配到该片段，可换时段重试或切换音源。";
                _lblTrackTitle.Text = "未识别到歌曲";
                _lblTrackMeta.Text = errMsg;
                _lblTrackDetail.Text = string.Format("耗时 {0:F1}s", resp != null ? resp.ElapsedMs / 1000.0 : 0.0);
                _btnViewNcm.Visible = false;
                _btnViewShazam.Visible = false;
                SetActionButtonsEnabled(false);
                if (finishSession) FinishSessionUi(errMsg, UiTheme.Warning, false);
                return;
            }

            // 双引擎均命中时始终显示切换按钮，方便按不同歌手/标题分别跳转各平台搜索
            bool bothMatched = hasNcm && hasSz;
            _btnViewNcm.Visible = bothMatched;
            _btnViewShazam.Visible = bothMatched;

            string primaryEngine = hasNcm ? "netease" : "shazam";
            SwitchDisplayedEngine(primaryEngine);

            if (finishSession)
            {
                if (!_historySavedForSession && _cfg.Settings.MusicRecSaveHistory)
                {
                    _historySavedForSession = true;
                    var matchedList = new List<string>();
                    if (hasNcm) matchedList.Add("netease");
                    if (hasSz) matchedList.Add("shazam");
                    var primaryTrack = hasNcm ? ncm.Track : sz.Track;
                    long displayOffset = primaryTrack.OffsetMs > 0 ? primaryTrack.OffsetMs : clipOffsetMs;

                    MusicRecHistoryStore.Insert(new MusicRecHistoryRecord
                    {
                        CreatedUtc = DateTime.UtcNow.ToString("o"),
                        SourceType = _currentSourceType,
                        SourceLabel = _currentSourceLabel,
                        ClipOffsetMs = displayOffset,
                        MatchedEngines = string.Join(",", matchedList.ToArray()),
                        Title = primaryTrack.Title ?? "",
                        Artist = primaryTrack.Artist ?? "",
                        Album = primaryTrack.Album ?? "",
                        CoverUrl = primaryTrack.CoverUrl ?? "",
                        NcmId = hasNcm ? (ncm.Track.Id ?? "") : "",
                        NcmUrl = hasNcm ? (ncm.Track.Url ?? "") : "",
                        ShazamId = hasSz ? (sz.Track.Id ?? "") : "",
                        ShazamUrl = hasSz ? (sz.Track.Url ?? "") : "",
                        ElapsedMs = resp != null ? resp.ElapsedMs : 0
                    });
                }
                FinishSessionUi("✔ 识别成功：" + MusicRecService.FormatTrackCopyText(_activeTrack), UiTheme.Success, true);
            }
        }

        void SwitchDisplayedEngine(string engineName)
        {
            if (_lastResp == null) return;
            var res = _lastResp.GetEngine(engineName);
            if (res == null || res.Track == null) return;

            _activeEngineName = engineName;
            _activeTrack = res.Track;

            _btnViewNcm.BackColor = engineName == "netease" ? UiTheme.PrimarySoft : UiTheme.BtnNeutral;
            _btnViewNcm.ForeColor = engineName == "netease" ? UiTheme.Primary : UiTheme.TextMain;
            _btnViewShazam.BackColor = engineName == "shazam" ? UiTheme.PrimarySoft : UiTheme.BtnNeutral;
            _btnViewShazam.ForeColor = engineName == "shazam" ? UiTheme.Primary : UiTheme.TextMain;

            _lblTrackTitle.Text = FormatUtil.Ellipsis(_activeTrack.Title ?? "未知曲目", 34);
            string albumPart = string.IsNullOrEmpty(_activeTrack.Album) ? "" : ("  ·  " + _activeTrack.Album);
            _lblTrackMeta.Text = FormatUtil.Ellipsis((_activeTrack.Artist ?? "未知歌手") + albumPart, 56);
            string offPart = _activeTrack.OffsetMs > 0 ? ("匹配位置 " + MusicRecService.FormatOffsetMs(_activeTrack.OffsetMs) + "  ·  ") : "";
            _lblTrackDetail.Text = string.Format("{0}来源：{1}  ·  总耗时 {2:F1}s",
                offPart,
                engineName == "netease" ? "网易云音乐" : "Shazam",
                _lastResp.ElapsedMs / 1000.0);

            SetActionButtonsEnabled(true);
            UpdateSearchButtonTooltips();

            // 异步加载封面图（不阻塞 UI）
            string coverUrl = _activeTrack.CoverUrl;
            bool useProxyForCover = (engineName == "shazam") && _cfg.Settings.MusicRecShazamUseProxy;
            long gen = Interlocked.Read(ref _sessionGen);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var img = MusicRecService.LoadCoverImage(coverUrl, useProxyForCover, _hubCfg);
                if (img == null) return;
                UiInvoke(() =>
                {
                    if (IsDisposed || gen != Interlocked.Read(ref _sessionGen) || _activeEngineName != engineName)
                    {
                        img.Dispose();
                        return;
                    }
                    var old = _picCover.Image;
                    _picCover.Image = img;
                    if (old != null) old.Dispose();
                });
            });
        }

        void UpdateSearchButtonTooltips()
        {
            if (_tips == null || _activeTrack == null) return;
            string q = MusicRecService.FormatTrackCopyText(_activeTrack);
            _tips.SetToolTip(_btnCopy, "复制：" + q);
            var n = _lastResp != null ? _lastResp.GetEngine("netease") : null;
            var s = _lastResp != null ? _lastResp.GetEngine("shazam") : null;
            _tips.SetToolTip(_btnOpenNcm, (n != null && n.Track != null && !string.IsNullOrEmpty(n.Track.Url))
                ? ("打开网易云单曲：" + MusicRecService.FormatTrackCopyText(n.Track))
                : ("在网易云搜索：" + q));
            _tips.SetToolTip(_btnOpenShazam, (s != null && s.Track != null && !string.IsNullOrEmpty(s.Track.Url))
                ? ("打开 Shazam 单曲：" + MusicRecService.FormatTrackCopyText(s.Track))
                : ("在 Shazam 搜索：" + q));
            _tips.SetToolTip(_btnSearchKugou, "在酷狗搜索：" + q);
            _tips.SetToolTip(_btnSearchQQ, "在 QQ音乐 搜索：" + q);
            _tips.SetToolTip(_btnSearchYouTube, "在 YouTube 搜索：" + q);
            _tips.SetToolTip(_btnSearchYTMusic, "在 YouTube Music 搜索：" + q);
            _tips.SetToolTip(_btnSearchBili, "在哔哩哔哩搜索：" + q);
            _tips.SetToolTip(_btnSearchDouyin, "在抖音搜索：" + q);
            _tips.SetToolTip(_btnSearchSpotify, "在 Spotify 搜索：" + q);
            _tips.SetToolTip(_btnSearchApple, "在 Apple Music 搜索：" + q);
        }

        string GetNetEaseOpenUrl()
        {
            if (_lastResp != null)
            {
                var n = _lastResp.GetEngine("netease");
                if (n != null && n.Track != null && !string.IsNullOrEmpty(n.Track.Url))
                    return n.Track.Url;
            }
            if (_activeTrack != null)
                return MusicRecService.BuildNetEaseSearchUrl(_activeTrack.Artist, _activeTrack.Title);
            return "";
        }

        string GetShazamOpenUrl()
        {
            if (_lastResp != null)
            {
                var s = _lastResp.GetEngine("shazam");
                if (s != null && s.Track != null && !string.IsNullOrEmpty(s.Track.Url))
                    return s.Track.Url;
            }
            if (_activeTrack != null)
                return MusicRecService.BuildShazamSearchUrl(_activeTrack.Artist, _activeTrack.Title);
            return "";
        }

        void OnRetryClick(object sender, EventArgs e)
        {
            if (!CheckEngineReady()) return;
            if (_inFileMode)
            {
                double nextOffset = _lastFileOffsetSec + 30.0;
                if (_fileTotalSec > 12.0 && nextOffset > _fileTotalSec - 6.0)
                    nextOffset = 0.0;
                StartFileRecognition(_initialFilePath, nextOffset);
            }
            else
            {
                StartLiveRecognition();
            }
        }

        void FinishSessionUi(string statusMsg, Color color, bool success)
        {
            UiInvoke(() =>
            {
                if (IsDisposed) return;
                _isRunning = false;
                _btnAction.Text = _inFileMode ? "▶ 重新识别" : "▶ 开始识曲";
                _btnAction.BackColor = UiTheme.PrimarySoft;
                _btnAction.ForeColor = UiTheme.Primary;
                if (!_inFileMode) _cboSource.Enabled = true;
                _levelFill.Width = 0;
                if (!string.IsNullOrEmpty(statusMsg))
                {
                    _lblStatus.ForeColor = color;
                    _lblStatus.Text = statusMsg;
                }
                if (success) _lblTimer.Text = "完成";
            });
        }

        void CancelActiveSession()
        {
            Interlocked.Increment(ref _sessionGen);
            _isRunning = false;
            var cts = _sessionCts;
            _sessionCts = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                try { cts.Dispose(); } catch { }
            }
            if (_recorder != null)
            {
                try { _recorder.Stop(); } catch { }
            }
            _btnAction.Text = _inFileMode ? "▶ 重新识别" : "▶ 开始识曲";
            _btnAction.BackColor = UiTheme.PrimarySoft;
            _btnAction.ForeColor = UiTheme.Primary;
            if (!_inFileMode) _cboSource.Enabled = true;
        }

        void TrackTempWav(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            lock (_tempLock) _tempWavs.Add(path);
        }

        void CleanupAllTempWavs()
        {
            lock (_tempLock)
            {
                foreach (string f in _tempWavs) MusicRecService.TryDeleteTempWav(f);
                _tempWavs.Clear();
            }
        }

        static void OpenUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        void UiInvoke(Action act)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                if (InvokeRequired) BeginInvoke(act);
                else act();
            }
            catch { }
        }
    }

    internal class MusicRecHistoryForm : Form
    {
        TextBox _txtSearch;
        DoubleBufferedListView _lv;
        Button _btnCopy, _btnNcm, _btnShazam, _btnKugou, _btnQQ, _btnYT, _btnYTM, _btnBili, _btnDouyin, _btnSpotify, _btnApple, _btnDel, _btnClear;

        public MusicRecHistoryForm()
        {
            UiTheme.ApplyFormBase(this);
            Text = "📜 听歌识曲历史记录（toolbox_audit.db）";
            MinimumSize = new Size(840, 440);
            ClientSize = new Size(840, 500);
            StartPosition = FormStartPosition.CenterParent;

            _txtSearch = new TextBox { Location = new Point(14, 14), Size = new Size(540, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            UiTheme.SetPlaceholder(_txtSearch, "搜索歌名、歌手、专辑或文件名…");
            _txtSearch.TextChanged += (s, e) => RefreshList();

            var btnRefresh = UiTheme.CreateButton("🔄 刷新", 564, 13, 76, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnRefresh.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRefresh.Click += (s, e) => RefreshList();

            _btnDel = UiTheme.CreateButton("🗑 删除选中", 648, 13, 94, 26, UiTheme.DangerSoft, UiTheme.Danger, false);
            _btnDel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnDel.Click += (s, e) =>
            {
                var r = SelectedRecord();
                if (r == null) return;
                MusicRecHistoryStore.DeleteById(r.Id);
                RefreshList();
            };

            _btnClear = UiTheme.CreateButton("清空", 750, 13, 74, 26, UiTheme.DangerSoft, UiTheme.Danger, false);
            _btnClear.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnClear.Click += (s, e) =>
            {
                if (MessageBox.Show("确定清空全部听歌识曲历史记录吗？", "确认", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                MusicRecHistoryStore.ClearAll();
                RefreshList();
            };

            _lv = new DoubleBufferedListView
            {
                Location = new Point(14, 48), Size = new Size(810, 392),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                View = View.Details, FullRowSelect = true, GridLines = true, MultiSelect = false,
                BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle
            };
            _lv.Columns.Add("时间", 136);
            _lv.Columns.Add("歌曲", 180);
            _lv.Columns.Add("歌手", 130);
            _lv.Columns.Add("专辑", 120);
            _lv.Columns.Add("引擎", 96);
            _lv.Columns.Add("音源", 132);
            _lv.SelectedIndexChanged += (s, e) => UpdateButtons();
            _lv.DoubleClick += (s, e) => CopySelected();

            _btnCopy = UiTheme.CreateButton("📋 复制", 14, 452, 72, 32, UiTheme.Primary, Color.White, true);
            _btnCopy.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnCopy.Click += (s, e) => CopySelected();

            _btnNcm = UiTheme.CreateButton("网易云", 92, 452, 64, 32, UiTheme.DangerSoft, UiTheme.Danger, true);
            _btnNcm.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnNcm.Click += (s, e) => OpenSelected("netease");

            _btnShazam = UiTheme.CreateButton("Shazam", 162, 452, 66, 32, UiTheme.PrimarySoft, UiTheme.Primary, true);
            _btnShazam.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnShazam.Click += (s, e) => OpenSelected("shazam");

            _btnKugou = UiTheme.CreateButton("酷狗", 234, 452, 54, 32, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnKugou.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnKugou.Click += (s, e) => OpenSelected("kugou");

            _btnQQ = UiTheme.CreateButton("QQ音乐", 294, 452, 66, 32, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnQQ.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnQQ.Click += (s, e) => OpenSelected("qq");

            _btnYT = UiTheme.CreateButton("YouTube", 366, 452, 72, 32, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnYT.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnYT.Click += (s, e) => OpenSelected("youtube");

            _btnYTM = UiTheme.CreateButton("YT Music", 444, 452, 76, 32, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnYTM.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnYTM.Click += (s, e) => OpenSelected("ytmusic");

            _btnBili = UiTheme.CreateButton("B站", 526, 452, 50, 32, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnBili.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnBili.Click += (s, e) => OpenSelected("bilibili");

            _btnDouyin = UiTheme.CreateButton("抖音", 582, 452, 52, 32, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnDouyin.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnDouyin.Click += (s, e) => OpenSelected("douyin");

            _btnSpotify = UiTheme.CreateButton("Spotify", 640, 452, 68, 32, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnSpotify.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnSpotify.Click += (s, e) => OpenSelected("spotify");

            _btnApple = UiTheme.CreateButton("Apple Music", 714, 452, 110, 32, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnApple.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnApple.Click += (s, e) => OpenSelected("apple");

            Controls.AddRange(new Control[]
            {
                _txtSearch, btnRefresh, _btnDel, _btnClear, _lv,
                _btnCopy, _btnNcm, _btnShazam, _btnKugou, _btnQQ, _btnYT, _btnYTM, _btnBili, _btnDouyin, _btnSpotify, _btnApple
            });
            RefreshList();
        }

        MusicRecHistoryRecord SelectedRecord()
        {
            return _lv.SelectedItems.Count > 0 ? (_lv.SelectedItems[0].Tag as MusicRecHistoryRecord) : null;
        }

        void UpdateButtons()
        {
            bool en = SelectedRecord() != null;
            _btnCopy.Enabled = en;
            _btnNcm.Enabled = en;
            _btnShazam.Enabled = en;
            _btnKugou.Enabled = en;
            _btnQQ.Enabled = en;
            _btnYT.Enabled = en;
            _btnYTM.Enabled = en;
            _btnBili.Enabled = en;
            _btnDouyin.Enabled = en;
            _btnSpotify.Enabled = en;
            _btnApple.Enabled = en;
            _btnDel.Enabled = en;
        }

        void RefreshList()
        {
            var items = MusicRecHistoryStore.QueryRecent(_txtSearch.Text, 300);
            _lv.BeginUpdate();
            _lv.Items.Clear();
            foreach (var r in items)
            {
                string ts = r.CreatedUtc;
                DateTime dt;
                if (DateTime.TryParse(r.CreatedUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out dt))
                    ts = dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

                string src = r.SourceType == "file" ? Path.GetFileName(r.SourceLabel ?? "") : (r.SourceType == "loopback" ? "声卡内录" : "麦克风");
                string eng = (r.MatchedEngines ?? "").Replace("netease", "网易云").Replace("shazam", "Shazam").Replace(",", " + ");
                var lvi = new ListViewItem(new[] { ts, r.Title, r.Artist, r.Album, eng, src }) { Tag = r };
                _lv.Items.Add(lvi);
            }
            _lv.EndUpdate();
            UpdateButtons();
        }

        void CopySelected()
        {
            var r = SelectedRecord();
            if (r == null) return;
            string txt = string.IsNullOrEmpty(r.Artist) ? r.Title : (r.Artist + " - " + r.Title);
            UiTheme.CopyTextSafe(txt);
        }

        void OpenSelected(string target)
        {
            var r = SelectedRecord();
            if (r == null) return;
            string url = "";
            if (target == "netease") url = !string.IsNullOrEmpty(r.NcmUrl) ? r.NcmUrl : MusicRecService.BuildNetEaseSearchUrl(r.Artist, r.Title);
            else if (target == "shazam") url = !string.IsNullOrEmpty(r.ShazamUrl) ? r.ShazamUrl : MusicRecService.BuildShazamSearchUrl(r.Artist, r.Title);
            else if (target == "kugou") url = MusicRecService.BuildKugouSearchUrl(r.Artist, r.Title);
            else if (target == "qq") url = MusicRecService.BuildQQMusicSearchUrl(r.Artist, r.Title);
            else if (target == "youtube") url = MusicRecService.BuildYouTubeSearchUrl(r.Artist, r.Title);
            else if (target == "ytmusic") url = MusicRecService.BuildYouTubeMusicSearchUrl(r.Artist, r.Title);
            else if (target == "bilibili") url = MusicRecService.BuildBilibiliSearchUrl(r.Artist, r.Title);
            else if (target == "douyin") url = MusicRecService.BuildDouyinSearchUrl(r.Artist, r.Title);
            else if (target == "spotify") url = MusicRecService.BuildSpotifySearchUrl(r.Artist, r.Title);
            else if (target == "apple") url = MusicRecService.BuildAppleMusicSearchUrl(r.Artist, r.Title);
            if (!string.IsNullOrEmpty(url))
            {
                try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
            }
        }
    }
}
