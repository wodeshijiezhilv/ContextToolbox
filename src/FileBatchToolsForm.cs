// FileBatchToolsForm.cs
// 批量文件整理工具集（原生 C# 实现并全量接入 SQLite 撤销树）：
//   1. DissolveFoldersForm — 批量解散文件夹（支持递归、移动/复制/ZIP备份、空目录清理）
//   2. ClassifyFilesForm   — 文件夹智能归档（扩展名 / 体积区间 / 修改日期规则）
//   3. LatestFilesForm     — 按 Name-YYYYMMDDhhmmss 筛选每组最新文件
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace ContextToolbox
{
    internal static class BatchToolSafety
    {
        public static bool IsSafeTargetDir(string rawDir, out string reason)
        {
            reason = null;
            if (string.IsNullOrEmpty(rawDir)) { reason = "目录路径为空。"; return false; }
            string full;
            try { full = Path.GetFullPath(rawDir).TrimEnd('\\'); }
            catch (Exception ex) { reason = "路径格式无效：" + ex.Message; return false; }

            if (!Directory.Exists(full)) { reason = "目录不存在：" + full; return false; }

            // 磁盘根目录保护 (C:\, D:\)
            if (full.Length <= 2 && full.EndsWith(":", StringComparison.Ordinal))
            {
                reason = "已拦截磁盘根目录操作，防止误处理整盘文件：" + full;
                return false;
            }

            string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
            if (string.Equals(full, userHome, StringComparison.OrdinalIgnoreCase))
            {
                reason = "已拦截用户主目录根路径，请选择具体的项目或工作子文件夹：" + full;
                return false;
            }

            string[] blockedPrefixes = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            };
            foreach (string bp in blockedPrefixes)
            {
                if (string.IsNullOrEmpty(bp)) continue;
                string b = bp.TrimEnd('\\');
                if (string.Equals(full, b, StringComparison.OrdinalIgnoreCase)
                    || full.StartsWith(b + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    reason = "受保护的系统或应用数据目录，已阻止自动修改：" + full;
                    return false;
                }
            }
            return true;
        }

        public static bool ExecuteBatch(string kind, string title, string targetDir, List<BatchActionDto> items, out string message)
        {
            var resp = DaemonClient.SendRequest(new DaemonCommand
            {
                Action = "undo_tree_batch",
                Kind = kind,
                BatchTitle = title,
                DestDir = targetDir,
                SourceTag = "context_menu",
                BatchItems = items
            }, true);

            if (resp != null && resp.Available)
            {
                message = resp.Message ?? (resp.Ok ? "完成" : "失败");
                return resp.Ok;
            }

            // 若数据库不可用则直接回退执行文件系统操作
            int ok = 0, fail = 0;
            string err = "";
            foreach (var it in items)
            {
                try
                {
                    if (it.Action == "mkdir" && !string.IsNullOrEmpty(it.Dst))
                    {
                        if (!Directory.Exists(it.Dst)) Directory.CreateDirectory(it.Dst);
                        ok++;
                    }
                    else if ((it.Action == "move" || it.Action == "copy") && File.Exists(it.Src))
                    {
                        string p = Path.GetDirectoryName(it.Dst);
                        if (!string.IsNullOrEmpty(p) && !Directory.Exists(p)) Directory.CreateDirectory(p);
                        string dst = it.Dst;
                        if (File.Exists(dst))
                        {
                            if (it.Conflict == "skip") continue;
                            if (it.Conflict == "rename") dst = MakeUniquePath(dst);
                        }
                        if (it.Action == "move") VaultManager.RestoreFromVault(it.Src, dst, true);
                        else File.Copy(it.Src, dst, true);
                        ok++;
                    }
                    else if (it.Action == "rmdir" && Directory.Exists(it.Src) && VaultManager.IsDirectoryEmpty(it.Src))
                    {
                        Directory.Delete(it.Src, false);
                        ok++;
                    }
                }
                catch (Exception ex) { fail++; err = ex.Message; }
            }
            message = fail == 0 ? string.Format("已完成 {0} 项操作（无 SQLite 降级模式）", ok) : string.Format("完成 {0} 项，失败 {1} 项：{2}", ok, fail, err);
            return ok > 0 && fail == 0;
        }

        public static string MakeUniquePath(string path)
        {
            string dir = Path.GetDirectoryName(path) ?? "";
            string stem = Path.GetFileNameWithoutExtension(path);
            string ext = Path.GetExtension(path);
            for (int i = 1; i < 10000; i++)
            {
                string cand = Path.Combine(dir, string.Format("{0}_{1}{2}", stem, i, ext));
                if (!File.Exists(cand)) return cand;
            }
            return Path.Combine(dir, stem + "_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ext);
        }
    }

    // =========================================================================
    // 1. 批量解散文件夹
    // =========================================================================
    internal class DissolveFoldersForm : Form
    {
        const int MaxSafeFileCount = 30000;
        readonly List<string> _folders = new List<string>();
        TextBox _txtTarget;
        CheckBox _chkRecursive, _chkCleanEmpty;
        ComboBox _cboMode, _cboConflict;
        DoubleBufferedListView _lvPreview;
        Label _lblStatus;
        Button _btnRun, _btnScan;
        readonly List<BatchActionDto> _planned = new List<BatchActionDto>();
        int _plannedFileCount;
        long _plannedBytes;

        public DissolveFoldersForm(IEnumerable<string> initialFolders)
        {
            if (initialFolders != null)
            {
                foreach (string d in initialFolders)
                {
                    if (!string.IsNullOrEmpty(d) && Directory.Exists(d))
                        _folders.Add(Path.GetFullPath(d));
                }
            }
            InitializeUi();
            Shown += (s, e) => { if (_folders.Count > 0) ScanPreviewAsync(); };
        }

        void InitializeUi()
        {
            DoubleBuffered = true;
            UiTheme.ApplyFormBase(this);
            Text = "📂 批量解散文件夹（提级提取 · 接入 SQLite 撤销树）";
            Size = new Size(760, 520);
            MinimumSize = new Size(640, 440);
            StartPosition = FormStartPosition.CenterScreen;

            var cardTop = new Panel { Location = new Point(12, 12), Size = new Size(720, 122), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, BackColor = UiTheme.CardBg };
            cardTop.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, cardTop.ClientRectangle, UiTheme.CardBorder, 6);

            var lblH = new Label { Location = new Point(14, 10), Size = new Size(460, 22), Font = UiTheme.FontBold(10F), ForeColor = UiTheme.Teal, Text = "将所选文件夹内部的文件提取到外层（或当前父目录），支持安全一键撤回" };
            _txtTarget = new TextBox
            {
                Location = new Point(14, 38),
                Size = new Size(516, 24),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                ReadOnly = true,
                Text = _folders.Count > 0 ? string.Join(" ; ", _folders.ToArray()) : "请选择要解散的文件夹..."
            };
            var btnPick = UiTheme.CreateButton("📁 添加/更换目录", 538, 37, 168, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnPick.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnPick.Click += (s, e) =>
            {
                string d = FolderPicker.PickFolder("选择要解散的文件夹");
                if (!string.IsNullOrEmpty(d))
                {
                    _folders.Clear();
                    _folders.Add(Path.GetFullPath(d));
                    _txtTarget.Text = _folders[0];
                    ScanPreviewAsync();
                }
            };

            _chkRecursive = new CheckBox { Location = new Point(14, 72), Size = new Size(176, 22), Checked = true, Text = "递归提取深层子目录" };
            _chkCleanEmpty = new CheckBox { Location = new Point(196, 72), Size = new Size(176, 22), Checked = true, Text = "移动后清理空文件夹" };

            var lblM = new Label { Location = new Point(382, 74), Size = new Size(42, 20), Text = "方式:", ForeColor = UiTheme.TextSub };
            _cboMode = new ComboBox { Location = new Point(424, 71), Size = new Size(146, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboMode.Items.AddRange(new object[] { "移动文件（解散）", "复制保留原件", "复制并先 ZIP 备份" });
            _cboMode.SelectedIndex = 0;

            var lblC = new Label { Location = new Point(576, 74), Size = new Size(42, 20), Text = "重名:", ForeColor = UiTheme.TextSub };
            _cboConflict = new ComboBox { Location = new Point(618, 71), Size = new Size(88, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboConflict.Items.AddRange(new object[] { "自动重命名", "跳过", "覆盖(Vault)" });
            _cboConflict.SelectedIndex = 0;

            _chkRecursive.CheckedChanged += (s, e) => ScanPreviewAsync();
            _chkCleanEmpty.CheckedChanged += (s, e) => ScanPreviewAsync();
            _cboMode.SelectedIndexChanged += (s, e) => { _chkCleanEmpty.Enabled = (_cboMode.SelectedIndex == 0); ScanPreviewAsync(); };
            _cboConflict.SelectedIndexChanged += (s, e) => ScanPreviewAsync();

            var lblHint = new Label { Location = new Point(14, 98), Size = new Size(690, 18), Font = UiTheme.FontRegular(8.2F), ForeColor = UiTheme.TextSub, Text = "操作通过后台守护进程写入 SQLite 撤销树，完成后可直接在「🌳 撤销树与历史」回滚恢复。" };
            cardTop.Controls.AddRange(new Control[] { lblH, _txtTarget, btnPick, _chkRecursive, _chkCleanEmpty, lblM, _cboMode, lblC, _cboConflict, lblHint });

            _lvPreview = new DoubleBufferedListView
            {
                Location = new Point(12, 142),
                Size = new Size(720, 276),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            _lvPreview.Columns.Add("动作", 68, HorizontalAlignment.Center);
            _lvPreview.Columns.Add("源路径", 320, HorizontalAlignment.Left);
            _lvPreview.Columns.Add("目标路径", 320, HorizontalAlignment.Left);

            _lblStatus = new Label { Location = new Point(14, 430), Size = new Size(440, 24), Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right, Font = UiTheme.FontRegular(8.8F), ForeColor = UiTheme.TextSub, Text = "就绪" };
            _btnScan = UiTheme.CreateButton("🔄 重新扫描", 464, 424, 102, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnScan.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            _btnScan.Click += (s, e) => ScanPreviewAsync();

            _btnRun = UiTheme.CreateButton("▶ 执行解散（入撤销树）", 574, 424, 158, 34, UiTheme.Teal, Color.White, true);
            _btnRun.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            _btnRun.Enabled = false;
            _btnRun.Click += OnExecuteClick;

            Controls.AddRange(new Control[] { cardTop, _lvPreview, _lblStatus, _btnScan, _btnRun });
        }

        void ScanPreviewAsync()
        {
            if (_folders.Count == 0) return;
            bool rec = _chkRecursive.Checked;
            bool cleanEmpty = _chkCleanEmpty.Checked && _cboMode.SelectedIndex == 0;
            bool isCopy = (_cboMode.SelectedIndex != 0);
            string[] confMap = { "rename", "skip", "overwrite" };
            string conf = confMap[Math.Max(0, Math.Min(2, _cboConflict.SelectedIndex))];

            _btnRun.Enabled = false;
            _lblStatus.Text = "正在扫描待提取文件与空目录...";

            ThreadPool.QueueUserWorkItem(_ =>
            {
                var plan = new List<BatchActionDto>();
                int filesCount = 0;
                long totalBytes = 0;
                string blockErr = null;

                foreach (string folder in _folders)
                {
                    string reason;
                    if (!BatchToolSafety.IsSafeTargetDir(folder, out reason)) { blockErr = reason; break; }

                    // 选中 1 个文件夹时，若用户选中文件夹内部子目录，提取到 folder 的父目录（传统解散）；否则提取到 folder 本身？
                    // 保持与原 dissolve_folders.py 一致：右键文件夹即把它里面的子文件夹提取到该文件夹当前层级（或右键多个子文件夹时提到它们的共同父目录）
                    string extractRoot = _folders.Count == 1 ? folder : (Path.GetDirectoryName(folder) ?? folder);
                    var searchDirs = new List<string>();
                    if (_folders.Count == 1)
                    {
                        foreach (string sub in Directory.GetDirectories(folder)) searchDirs.Add(sub);
                    }
                    else
                    {
                        searchDirs.Add(folder);
                    }

                    var allFiles = new List<string>();
                    var emptyCandidateDirs = new List<string>();
                    foreach (string sd in searchDirs)
                    {
                        CollectFilesAndDirs(sd, rec, allFiles, emptyCandidateDirs);
                        if (!rec) emptyCandidateDirs.Add(sd);
                    }

                    foreach (string f in allFiles)
                    {
                        filesCount++;
                        try { totalBytes += new FileInfo(f).Length; } catch { }
                        string dst = Path.Combine(extractRoot, Path.GetFileName(f));
                        plan.Add(new BatchActionDto
                        {
                            Action = isCopy ? "copy" : "move",
                            Src = f,
                            Dst = dst,
                            Conflict = conf
                        });
                    }

                    if (cleanEmpty)
                    {
                        // 深层优先删除（路径越长越先删）
                        emptyCandidateDirs.Sort((a, b) => b.Length.CompareTo(a.Length));
                        foreach (string ed in emptyCandidateDirs)
                            plan.Add(new BatchActionDto { Action = "rmdir", Src = ed });
                    }
                }

                try
                {
                    if (IsDisposed || !IsHandleCreated) return;
                    BeginInvoke((Action)(() =>
                    {
                        _planned.Clear();
                        _planned.AddRange(plan);
                        _plannedFileCount = filesCount;
                        _plannedBytes = totalBytes;

                        _lvPreview.BeginUpdate();
                        _lvPreview.Items.Clear();
                        int showMax = Math.Min(plan.Count, 300);
                        for (int i = 0; i < showMax; i++)
                        {
                            var p = plan[i];
                            var li = new ListViewItem(p.Action == "rmdir" ? "删空目录" : (p.Action == "copy" ? "复制" : "移动"));
                            li.SubItems.Add(p.Src ?? "");
                            li.SubItems.Add(p.Dst ?? "--");
                            if (p.Action == "rmdir") li.ForeColor = UiTheme.TextSub;
                            _lvPreview.Items.Add(li);
                        }
                        _lvPreview.EndUpdate();

                        if (!string.IsNullOrEmpty(blockErr))
                        {
                            _lblStatus.ForeColor = UiTheme.Danger;
                            _lblStatus.Text = blockErr;
                            _btnRun.Enabled = false;
                            return;
                        }
                        _lblStatus.ForeColor = UiTheme.TextSub;
                        _lblStatus.Text = string.Format("共发现 {0} 个文件（{1}），{2} 个待清理目录{3}",
                            filesCount, FormatUtil.FormatBytes(totalBytes), plan.Count - filesCount,
                            plan.Count > 300 ? "（预览前 300 条）" : "");
                        _btnRun.Enabled = (filesCount > 0);
                    }));
                }
                catch { }
            });
        }

        static void CollectFilesAndDirs(string dir, bool rec, List<string> files, List<string> dirs)
        {
            try
            {
                foreach (string f in Directory.GetFiles(dir)) files.Add(f);
                if (rec)
                {
                    foreach (string sub in Directory.GetDirectories(dir))
                        CollectFilesAndDirs(sub, true, files, dirs);
                    dirs.Add(dir);
                }
            }
            catch { }
        }

        void OnExecuteClick(object sender, EventArgs e)
        {
            if (_plannedFileCount > MaxSafeFileCount)
            {
                if (MessageBox.Show(string.Format("待处理文件数达 {0} 个（总大小 {1}），超过安全阈值 {2}，确定继续解散吗？",
                    _plannedFileCount, FormatUtil.FormatBytes(_plannedBytes), MaxSafeFileCount),
                    "大批量安全确认", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }

            bool zipBackup = (_cboMode.SelectedIndex == 2);
            bool isCopy = (_cboMode.SelectedIndex != 0);
            _btnRun.Enabled = false;
            _btnScan.Enabled = false;
            _lblStatus.Text = zipBackup ? "正在创建 ZIP 备份并执行解散..." : "正在执行解散并写入撤销树...";

            var batchCopy = new List<BatchActionDto>(_planned);
            string targetSummary = _folders.Count == 1 ? _folders[0] : (_folders.Count + " 个目录");
            string title = "解散文件夹：" + (_folders.Count == 1 ? Path.GetFileName(_folders[0]) : targetSummary);

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (zipBackup)
                    {
                        foreach (string folder in _folders)
                        {
                            string parent = Path.GetDirectoryName(folder) ?? folder;
                            string zipPath = Path.Combine(parent, Path.GetFileName(folder) + "_解散前备份_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".zip");
                            ZipFile.CreateFromDirectory(folder, zipPath, CompressionLevel.Fastest, true);
                        }
                    }
                    string msg;
                    bool ok = BatchToolSafety.ExecuteBatch(isCopy ? "copy" : "mixed", title, targetSummary, batchCopy, out msg);
                    BeginInvoke((Action)(() =>
                    {
                        _btnScan.Enabled = true;
                        _lblStatus.ForeColor = ok ? UiTheme.Success : UiTheme.Danger;
                        _lblStatus.Text = msg;
                        ModernDialog.Show(this, ok ? "✔ 解散完成" : "执行提示", msg, ok ? ModernDialogType.Success : ModernDialogType.Warning);
                        if (ok) ScanPreviewAsync();
                    }));
                }
                catch (Exception ex)
                {
                    BeginInvoke((Action)(() =>
                    {
                        _btnScan.Enabled = true;
                        _btnRun.Enabled = true;
                        ModernDialog.Show(this, "执行失败", ex.Message, ModernDialogType.Error);
                    }));
                }
            });
        }
    }

    // =========================================================================
    // 2. 文件夹归档整理
    // =========================================================================
    internal class ClassifyFilesForm : Form
    {
        internal class ClassifyRule
        {
            public bool Enabled;
            public string TargetFolder;
            public string RuleType; // ext | size | date
            public string RuleArg;
        }

        string _targetDir;
        TextBox _txtDir;
        CheckBox _chkRecursive;
        ComboBox _cboConflict;
        DoubleBufferedListView _lvRules;
        Label _lblStatus;
        Button _btnRun;
        readonly List<ClassifyRule> _rules = new List<ClassifyRule>();

        public ClassifyFilesForm(string dir)
        {
            _targetDir = (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) ? Path.GetFullPath(dir) : "";
            InitDefaultRules();
            InitializeUi();
            Shown += (s, e) => { if (!string.IsNullOrEmpty(_targetDir)) RefreshMatchCountsAsync(); };
        }

        void InitDefaultRules()
        {
            _rules.Clear();
            _rules.Add(new ClassifyRule { Enabled = true, TargetFolder = "03 软件", RuleType = "ext", RuleArg = ".exe, .msi, .bat, .cmd, .apk" });
            _rules.Add(new ClassifyRule { Enabled = true, TargetFolder = "04 视频", RuleType = "ext", RuleArg = ".mp4, .avi, .mov, .wmv, .mkv, .flv, .webm" });
            _rules.Add(new ClassifyRule { Enabled = true, TargetFolder = "05 图片", RuleType = "ext", RuleArg = ".jpg, .jpeg, .png, .gif, .bmp, .webp, .svg" });
            _rules.Add(new ClassifyRule { Enabled = true, TargetFolder = "06 文档", RuleType = "ext", RuleArg = ".doc, .docx, .pdf, .txt, .xls, .xlsx, .ppt, .pptx, .csv, .md, .log" });
            _rules.Add(new ClassifyRule { Enabled = true, TargetFolder = "07 压缩包", RuleType = "ext", RuleArg = ".zip, .rar, .7z, .tar, .gz" });
            _rules.Add(new ClassifyRule { Enabled = true, TargetFolder = "08 音乐", RuleType = "ext", RuleArg = ".mp3, .wav, .flac, .aac, .m4a, .ogg" });
            _rules.Add(new ClassifyRule { Enabled = false, TargetFolder = "09 大型文件", RuleType = "size", RuleArg = ">500M" });
            _rules.Add(new ClassifyRule { Enabled = false, TargetFolder = @"按月归档\{yyyy-MM}", RuleType = "date", RuleArg = "yyyy-MM" });
        }

        void InitializeUi()
        {
            DoubleBuffered = true;
            UiTheme.ApplyFormBase(this);
            Text = "🗂 文件夹智能归档整理（按扩展名 / 大小 / 日期 · 接入撤销树）";
            Size = new Size(760, 520);
            MinimumSize = new Size(640, 440);
            StartPosition = FormStartPosition.CenterScreen;

            var cardTop = new Panel { Location = new Point(12, 12), Size = new Size(720, 94), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, BackColor = UiTheme.CardBg };
            cardTop.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, cardTop.ClientRectangle, UiTheme.CardBorder, 6);

            _txtDir = new TextBox { Location = new Point(14, 14), Size = new Size(550, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, ReadOnly = true, Text = string.IsNullOrEmpty(_targetDir) ? "请选择要整理的文件夹..." : _targetDir };
            var btnPick = UiTheme.CreateButton("📁 选择目录", 572, 13, 134, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnPick.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnPick.Click += (s, e) =>
            {
                string d = FolderPicker.PickFolder("选择要归档整理的文件夹");
                if (!string.IsNullOrEmpty(d)) { _targetDir = Path.GetFullPath(d); _txtDir.Text = _targetDir; RefreshMatchCountsAsync(); }
            };

            _chkRecursive = new CheckBox { Location = new Point(14, 52), Size = new Size(260, 22), Checked = false, Text = "递归扫出深层子文件夹内的文件" };
            _chkRecursive.CheckedChanged += (s, e) => RefreshMatchCountsAsync();

            var lblC = new Label { Location = new Point(290, 54), Size = new Size(66, 20), Text = "冲突处理:", ForeColor = UiTheme.TextSub };
            _cboConflict = new ComboBox { Location = new Point(358, 51), Size = new Size(134, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboConflict.Items.AddRange(new object[] { "自动重命名", "跳过不处理", "覆盖 (入 Vault)" });
            _cboConflict.SelectedIndex = 0;

            var lblTip = new Label { Location = new Point(504, 54), Size = new Size(204, 20), Font = UiTheme.FontRegular(8.1F), ForeColor = UiTheme.TextSub, Text = "规则自上而下首次命中即归类" };
            cardTop.Controls.AddRange(new Control[] { _txtDir, btnPick, _chkRecursive, lblC, _cboConflict, lblTip });

            _lvRules = new DoubleBufferedListView
            {
                Location = new Point(12, 114),
                Size = new Size(720, 298),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                View = View.Details,
                CheckBoxes = true,
                FullRowSelect = true,
                GridLines = true,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            _lvRules.Columns.Add("启用", 54, HorizontalAlignment.Center);
            _lvRules.Columns.Add("目标子目录", 160, HorizontalAlignment.Left);
            _lvRules.Columns.Add("规则类型", 78, HorizontalAlignment.Center);
            _lvRules.Columns.Add("匹配参数（双击行可修改）", 306, HorizontalAlignment.Left);
            _lvRules.Columns.Add("预计命中", 96, HorizontalAlignment.Right);

            foreach (var r in _rules)
            {
                var li = new ListViewItem("") { Checked = r.Enabled, Tag = r };
                li.SubItems.Add(r.TargetFolder);
                li.SubItems.Add(r.RuleType);
                li.SubItems.Add(r.RuleArg);
                li.SubItems.Add("--");
                _lvRules.Items.Add(li);
            }
            _lvRules.ItemChecked += (s, e) =>
            {
                var r = e.Item != null ? e.Item.Tag as ClassifyRule : null;
                if (r != null) r.Enabled = e.Item.Checked;
                if (IsHandleCreated) BeginInvoke((Action)RefreshMatchCountsAsync);
            };
            _lvRules.DoubleClick += OnEditSelectedRule;

            _lblStatus = new Label { Location = new Point(14, 430), Size = new Size(440, 24), Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right, Font = UiTheme.FontRegular(8.8F), ForeColor = UiTheme.TextSub, Text = "就绪" };
            var btnScan = UiTheme.CreateButton("🔄 预估命中", 464, 424, 102, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnScan.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            btnScan.Click += (s, e) => RefreshMatchCountsAsync();

            _btnRun = UiTheme.CreateButton("▶ 开始归档（入撤销树）", 574, 424, 158, 34, UiTheme.Primary, Color.White, true);
            _btnRun.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            _btnRun.Enabled = false;
            _btnRun.Click += OnExecuteClassifyClick;

            Controls.AddRange(new Control[] { cardTop, _lvRules, _lblStatus, btnScan, _btnRun });
        }

        void OnEditSelectedRule(object sender, EventArgs e)
        {
            if (_lvRules.SelectedItems.Count == 0) return;
            var li = _lvRules.SelectedItems[0];
            var r = li.Tag as ClassifyRule;
            if (r == null) return;
            using (var dlg = new Form { Size = new Size(420, 190), StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, Text = "编辑归档规则" })
            {
                UiTheme.ApplyFormBase(dlg);
                var l1 = new Label { Location = new Point(14, 16), Size = new Size(90, 22), Text = "目标文件夹:" };
                var t1 = new TextBox { Location = new Point(108, 14), Size = new Size(280, 24), Text = r.TargetFolder };
                var l2 = new Label { Location = new Point(14, 52), Size = new Size(90, 22), Text = "参数(" + r.RuleType + "):" };
                var t2 = new TextBox { Location = new Point(108, 50), Size = new Size(280, 24), Text = r.RuleArg };
                var bOk = UiTheme.CreateButton("确定", 220, 102, 80, 30, UiTheme.Primary, Color.White, true); bOk.DialogResult = DialogResult.OK;
                var bCa = UiTheme.CreateButton("取消", 308, 102, 80, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false); bCa.DialogResult = DialogResult.Cancel;
                dlg.Controls.AddRange(new Control[] { l1, t1, l2, t2, bOk, bCa });
                dlg.AcceptButton = bOk;
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    r.TargetFolder = (t1.Text ?? "").Trim();
                    r.RuleArg = (t2.Text ?? "").Trim();
                    li.SubItems[1].Text = r.TargetFolder;
                    li.SubItems[3].Text = r.RuleArg;
                    RefreshMatchCountsAsync();
                }
            }
        }

        void RefreshMatchCountsAsync()
        {
            string reason;
            if (!BatchToolSafety.IsSafeTargetDir(_targetDir, out reason))
            {
                _lblStatus.ForeColor = UiTheme.Danger;
                _lblStatus.Text = reason;
                _btnRun.Enabled = false;
                return;
            }
            bool rec = _chkRecursive.Checked;
            string[] confMap = { "rename", "skip", "overwrite" };
            string conf = confMap[Math.Max(0, Math.Min(2, _cboConflict.SelectedIndex))];

            ThreadPool.QueueUserWorkItem(_ =>
            {
                int totalMatched;
                var perRuleCounts = new Dictionary<ClassifyRule, int>();
                BuildClassifyPlan(_targetDir, rec, conf, _rules, perRuleCounts, out totalMatched);
                try
                {
                    if (IsDisposed || !IsHandleCreated) return;
                    BeginInvoke((Action)(() =>
                    {
                        foreach (ListViewItem li in _lvRules.Items)
                        {
                            var r = li.Tag as ClassifyRule;
                            int cnt = (r != null && perRuleCounts.ContainsKey(r)) ? perRuleCounts[r] : 0;
                            li.SubItems[4].Text = cnt > 0 ? (cnt + " 文件") : "0";
                        }
                        _lblStatus.ForeColor = UiTheme.TextSub;
                        _lblStatus.Text = string.Format("预估命中 {0} 个文件将自动分类归档", totalMatched);
                        _btnRun.Enabled = (totalMatched > 0);
                    }));
                }
                catch { }
            });
        }

        static List<BatchActionDto> BuildClassifyPlan(
            string rootDir, bool rec, string conf, List<ClassifyRule> rules,
            Dictionary<ClassifyRule, int> counts, out int matchedFiles)
        {
            matchedFiles = 0;
            var actions = new List<BatchActionDto>();
            var mkDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var moveActions = new List<BatchActionDto>();

            var opt = rec ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            foreach (string f in Directory.GetFiles(rootDir, "*", opt))
            {
                string fDir = Path.GetDirectoryName(f) ?? "";
                // 递归时避免反复移动已经归档到目标文件夹名里的文件，简化只过滤撤销/日志自产目录
                ClassifyRule hit = null;
                string resolvedSub = null;
                foreach (var r in rules)
                {
                    if (!r.Enabled || string.IsNullOrEmpty(r.TargetFolder)) continue;
                    if (MatchRule(f, r, out resolvedSub)) { hit = r; break; }
                }
                if (hit == null || string.IsNullOrEmpty(resolvedSub)) continue;

                string destFolder = Path.Combine(rootDir, resolvedSub);
                if (string.Equals(fDir.TrimEnd('\\'), destFolder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    continue;

                if (counts != null)
                {
                    int c; counts.TryGetValue(hit, out c); counts[hit] = c + 1;
                }
                if (!Directory.Exists(destFolder) && !mkDirs.Contains(destFolder))
                {
                    mkDirs.Add(destFolder);
                    actions.Add(new BatchActionDto { Action = "mkdir", Dst = destFolder });
                }
                moveActions.Add(new BatchActionDto
                {
                    Action = "move",
                    Src = f,
                    Dst = Path.Combine(destFolder, Path.GetFileName(f)),
                    Conflict = conf
                });
                matchedFiles++;
            }
            actions.AddRange(moveActions);
            return actions;
        }

        static bool MatchRule(string filePath, ClassifyRule r, out string resolvedFolder)
        {
            resolvedFolder = r.TargetFolder;
            try
            {
                if (r.RuleType == "ext")
                {
                    string ext = Path.GetExtension(filePath).ToLowerInvariant();
                    foreach (string raw in (r.RuleArg ?? "").Split(','))
                    {
                        string pat = raw.Trim().ToLowerInvariant();
                        if (pat == "*" || (!string.IsNullOrEmpty(ext) && pat == ext)) return true;
                    }
                }
                else if (r.RuleType == "size")
                {
                    long len = new FileInfo(filePath).Length;
                    string arg = (r.RuleArg ?? "").Replace(" ", "");
                    if (arg.Contains("-"))
                    {
                        var sp = arg.Split('-');
                        if (sp.Length == 2) return len >= ParseSizeBytes(sp[0]) && len <= ParseSizeBytes(sp[1]);
                    }
                    else if (arg.StartsWith(">")) return len > ParseSizeBytes(arg.Substring(1));
                    else if (arg.StartsWith("<")) return len < ParseSizeBytes(arg.Substring(1));
                }
                else if (r.RuleType == "date")
                {
                    DateTime dt = File.GetLastWriteTime(filePath);
                    resolvedFolder = r.TargetFolder
                        .Replace("{yyyy-MM}", dt.ToString("yyyy-MM"))
                        .Replace("{yyyy年}", dt.ToString("yyyy年"))
                        .Replace("{yyyy}", dt.ToString("yyyy"))
                        .Replace("%Y-%m", dt.ToString("yyyy-MM"))
                        .Replace("%Y年", dt.ToString("yyyy年"));
                    return true;
                }
            }
            catch { }
            return false;
        }

        static long ParseSizeBytes(string s)
        {
            s = (s ?? "").Trim().ToUpperInvariant();
            long mult = 1;
            if (s.EndsWith("K") || s.EndsWith("KB")) { mult = 1024; s = s.TrimEnd('B', 'K'); }
            else if (s.EndsWith("M") || s.EndsWith("MB")) { mult = 1024L * 1024; s = s.TrimEnd('B', 'M'); }
            else if (s.EndsWith("G") || s.EndsWith("GB")) { mult = 1024L * 1024 * 1024; s = s.TrimEnd('B', 'G'); }
            double v;
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? (long)(v * mult) : 0;
        }

        void OnExecuteClassifyClick(object sender, EventArgs e)
        {
            string[] confMap = { "rename", "skip", "overwrite" };
            string conf = confMap[Math.Max(0, Math.Min(2, _cboConflict.SelectedIndex))];
            int matched;
            var actions = BuildClassifyPlan(_targetDir, _chkRecursive.Checked, conf, _rules, null, out matched);
            if (actions.Count == 0) return;

            _btnRun.Enabled = false;
            _lblStatus.Text = "正在执行归档并写入撤销树...";
            string title = "归档整理：" + Path.GetFileName(_targetDir);
            string targetDir = _targetDir;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                string msg;
                bool ok = BatchToolSafety.ExecuteBatch("mixed", title, targetDir, actions, out msg);
                BeginInvoke((Action)(() =>
                {
                    _lblStatus.ForeColor = ok ? UiTheme.Success : UiTheme.Danger;
                    _lblStatus.Text = msg;
                    ModernDialog.Show(this, ok ? "✔ 归档完成" : "执行提示", msg, ok ? ModernDialogType.Success : ModernDialogType.Warning);
                    RefreshMatchCountsAsync();
                }));
            });
        }
    }

    // =========================================================================
    // 3. 筛选最新文件 (Name-YYYYMMDDhhmmss.ext)
    // =========================================================================
    internal class LatestFilesForm : Form
    {
        static readonly Regex NameTsRegex = new Regex(@"^(?<name>.+)-(?<ts>\d{14})(?<ext>\.[^.]+)$", RegexOptions.Compiled);
        string _targetDir;
        TextBox _txtDir, _txtOutName;
        DoubleBufferedListView _lvPreview;
        Label _lblStatus;
        Button _btnRun;
        readonly List<string> _latestFiles = new List<string>();

        public LatestFilesForm(string dir)
        {
            _targetDir = (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) ? Path.GetFullPath(dir) : "";
            InitializeUi();
            Shown += (s, e) => { if (!string.IsNullOrEmpty(_targetDir)) ScanAsync(); };
        }

        void InitializeUi()
        {
            DoubleBuffered = true;
            UiTheme.ApplyFormBase(this);
            Text = "🕒 筛选最新时间戳文件（文件名-YYYYMMDDhhmmss.扩展名）";
            Size = new Size(700, 470);
            StartPosition = FormStartPosition.CenterScreen;

            var cardTop = new Panel { Location = new Point(12, 12), Size = new Size(660, 82), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, BackColor = UiTheme.CardBg };
            cardTop.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, cardTop.ClientRectangle, UiTheme.CardBorder, 6);

            _txtDir = new TextBox { Location = new Point(14, 14), Size = new Size(494, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, ReadOnly = true, Text = string.IsNullOrEmpty(_targetDir) ? "请选择文件夹..." : _targetDir };
            var btnPick = UiTheme.CreateButton("📁 选择文件夹", 516, 13, 130, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnPick.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnPick.Click += (s, e) => { string d = FolderPicker.PickFolder("选择待筛选的文件夹"); if (!string.IsNullOrEmpty(d)) { _targetDir = Path.GetFullPath(d); _txtDir.Text = _targetDir; ScanAsync(); } };

            var lblOut = new Label { Location = new Point(14, 48), Size = new Size(92, 22), Text = "输出子目录名:", ForeColor = UiTheme.TextSub };
            _txtOutName = new TextBox { Location = new Point(110, 45), Size = new Size(180, 24), Text = "最新文件" };
            var lblHint = new Label { Location = new Point(304, 48), Size = new Size(340, 20), Font = UiTheme.FontRegular(8.2F), ForeColor = UiTheme.TextSub, Text = "同组只保留时间戳最新一份并复制，操作可从撤销树一键撤回" };
            cardTop.Controls.AddRange(new Control[] { _txtDir, btnPick, lblOut, _txtOutName, lblHint });

            _lvPreview = new DoubleBufferedListView
            {
                Location = new Point(12, 102),
                Size = new Size(660, 268),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            _lvPreview.Columns.Add("同组前缀", 220, HorizontalAlignment.Left);
            _lvPreview.Columns.Add("选中最新文件", 280, HorizontalAlignment.Left);
            _lvPreview.Columns.Add("时间戳", 142, HorizontalAlignment.Center);

            _lblStatus = new Label { Location = new Point(14, 384), Size = new Size(440, 24), Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right, Font = UiTheme.FontRegular(8.8F), ForeColor = UiTheme.TextSub, Text = "就绪" };
            _btnRun = UiTheme.CreateButton("▶ 提取最新文件（入撤销树）", 482, 378, 190, 34, UiTheme.Primary, Color.White, true);
            _btnRun.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            _btnRun.Enabled = false;
            _btnRun.Click += OnExecuteClick;

            Controls.AddRange(new Control[] { cardTop, _lvPreview, _lblStatus, _btnRun });
        }

        void ScanAsync()
        {
            if (string.IsNullOrEmpty(_targetDir) || !Directory.Exists(_targetDir)) return;
            _latestFiles.Clear();
            _lvPreview.Items.Clear();
            int skipped = 0;
            var best = new Dictionary<string, KeyValuePair<DateTime, string>>(StringComparer.OrdinalIgnoreCase);

            foreach (string f in Directory.GetFiles(_targetDir, "*", SearchOption.TopDirectoryOnly))
            {
                string fname = Path.GetFileName(f);
                var m = NameTsRegex.Match(fname);
                DateTime dt;
                if (!m.Success || !DateTime.TryParseExact(m.Groups["ts"].Value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
                {
                    skipped++;
                    continue;
                }
                string key = m.Groups["name"].Value + "|" + m.Groups["ext"].Value.ToLowerInvariant();
                KeyValuePair<DateTime, string> cur;
                if (!best.TryGetValue(key, out cur) || dt > cur.Key)
                    best[key] = new KeyValuePair<DateTime, string>(dt, f);
            }

            _lvPreview.BeginUpdate();
            foreach (var kv in best)
            {
                _latestFiles.Add(kv.Value.Value);
                var li = new ListViewItem(kv.Key.Replace("|", ""));
                li.SubItems.Add(Path.GetFileName(kv.Value.Value));
                li.SubItems.Add(kv.Value.Key.ToString("yyyy-MM-dd HH:mm:ss"));
                _lvPreview.Items.Add(li);
            }
            _lvPreview.EndUpdate();

            _lblStatus.Text = string.Format("共选出 {0} 组最新文件，跳过不匹配文件名 {1} 个", _latestFiles.Count, skipped);
            _btnRun.Enabled = (_latestFiles.Count > 0);
        }

        void OnExecuteClick(object sender, EventArgs e)
        {
            if (_latestFiles.Count == 0) return;
            string outSub = (_txtOutName.Text ?? "").Trim();
            if (string.IsNullOrEmpty(outSub)) outSub = "最新文件";
            string outDir = Path.Combine(_targetDir, outSub);

            var actions = new List<BatchActionDto>();
            if (!Directory.Exists(outDir))
                actions.Add(new BatchActionDto { Action = "mkdir", Dst = outDir });
            foreach (string src in _latestFiles)
                actions.Add(new BatchActionDto { Action = "copy", Src = src, Dst = Path.Combine(outDir, Path.GetFileName(src)), Conflict = "overwrite" });

            _btnRun.Enabled = false;
            string title = "筛选最新文件：" + Path.GetFileName(_targetDir);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string msg;
                bool ok = BatchToolSafety.ExecuteBatch("copy", title, outDir, actions, out msg);
                BeginInvoke((Action)(() =>
                {
                    _btnRun.Enabled = true;
                    _lblStatus.ForeColor = ok ? UiTheme.Success : UiTheme.Danger;
                    _lblStatus.Text = msg;
                    ModernDialog.Show(this, ok ? "✔ 筛选提取完成" : "执行提示", msg + "\r\n目标目录：" + outDir, ok ? ModernDialogType.Success : ModernDialogType.Warning);
                }));
            });
        }
    }
}
