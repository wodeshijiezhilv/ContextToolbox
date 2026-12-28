// ImageObfuscatorForm.cs
// 图片混淆 / 解混淆独立工具窗（纯 C# GDI+ LockBits 零依赖实现）：
//   - 支持 JIGSAW (拼图置乱)、HILBERT (希尔伯特空间填充曲线)、XOR_NOISE (像素流异或)、SCANLINE (水平/垂直扫描线)
//   - 无损 PNG 输出并内置 RFC 2083 tEXt Chunk（写入/读取 OriginalSize）实现精确无裁切还原
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ContextToolbox
{
    internal class ImageObfuscatorForm : Form
    {
        static readonly HashSet<string> ImageExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp" };

        readonly List<string> _inputs = new List<string>();
        TextBox _txtInput, _txtOutDir, _txtSeed;
        ComboBox _cboMethod, _cboOrient;
        NumericUpDown _numGridSize;
        CheckBox _chkShowSeed, _chkOpenAfter, _chkInPlace;
        Button _btnPickOut;
        Label _lblStatus;
        Button _btnObf, _btnDeobf, _btnHistory;

        public ImageObfuscatorForm(IEnumerable<string> initialPaths)
        {
            if (initialPaths != null)
            {
                foreach (string p in initialPaths)
                {
                    if (string.IsNullOrEmpty(p)) continue;
                    if (Directory.Exists(p))
                    {
                        foreach (string f in Directory.GetFiles(p))
                            if (ImageExts.Contains(Path.GetExtension(f))) _inputs.Add(f);
                    }
                    else if (File.Exists(p) && ImageExts.Contains(Path.GetExtension(p)))
                    {
                        _inputs.Add(p);
                    }
                }
            }
            InitializeUi();
        }

        void InitializeUi()
        {
            DoubleBuffered = true;
            UiTheme.ApplyFormBase(this);
            Text = "🖼 图片混淆 / 解混淆处理（Jigsaw · Hilbert · XOR · Scanline）";
            Size = new Size(640, 416);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            var card = new Panel { Location = new Point(14, 14), Size = new Size(596, 294), BackColor = UiTheme.CardBg };
            card.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card.ClientRectangle, UiTheme.CardBorder, 6);

            var lblH = new Label { Location = new Point(16, 12), Size = new Size(560, 22), Font = UiTheme.FontBold(10F), ForeColor = UiTheme.Teal, Text = "对图片执行无损 PNG 置乱/加密混淆，并凭相同密钥无损还原（支持多选图片或整目录）" };

            var l1 = new Label { Location = new Point(16, 46), Size = new Size(80, 22), Text = "输入图片:", ForeColor = UiTheme.TextSub };
            _txtInput = new TextBox
            {
                Location = new Point(100, 44),
                Size = new Size(340, 24),
                ReadOnly = true,
                Text = _inputs.Count == 0 ? "请选择图片文件或含图片的文件夹..." : (_inputs.Count == 1 ? _inputs[0] : string.Format("已选 {0} 张图片（首个：{1}）", _inputs.Count, Path.GetFileName(_inputs[0])))
            };
            var bPickF = UiTheme.CreateButton("选图片", 446, 43, 66, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            bPickF.Click += (s, e) =>
            {
                using (var ofd = new OpenFileDialog { Multiselect = true, Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.gif" })
                {
                    if (ofd.ShowDialog(this) == DialogResult.OK)
                    {
                        _inputs.Clear(); _inputs.AddRange(ofd.FileNames);
                        UpdateInputText();
                    }
                }
            };
            var bPickD = UiTheme.CreateButton("选目录", 518, 43, 66, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            bPickD.Click += (s, e) =>
            {
                string d = FolderPicker.PickFolder("选择包含图片的文件夹");
                if (!string.IsNullOrEmpty(d))
                {
                    _inputs.Clear();
                    foreach (string f in Directory.GetFiles(d)) if (ImageExts.Contains(Path.GetExtension(f))) _inputs.Add(f);
                    UpdateInputText();
                }
            };

            string defOut = _inputs.Count > 0 ? Path.GetDirectoryName(_inputs[0]) : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            _chkInPlace = new CheckBox
            {
                Location = new Point(100, 76),
                Size = new Size(480, 22),
                Checked = true,
                ForeColor = UiTheme.Primary,
                Text = "直接输出到原图同目录（不新建子目录，自动命名 A_混淆_时间戳 / A_还原_时间戳）"
            };

            var l2 = new Label { Location = new Point(16, 104), Size = new Size(80, 22), Text = "自定义目录:", ForeColor = UiTheme.TextSub };
            _txtOutDir = new TextBox { Location = new Point(100, 102), Size = new Size(394, 24), Text = defOut, Enabled = false };
            _btnPickOut = UiTheme.CreateButton("浏览...", 500, 101, 84, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnPickOut.Enabled = false;
            _btnPickOut.Click += (s, e) => { string d = FolderPicker.PickFolder("选择输出文件夹"); if (!string.IsNullOrEmpty(d)) _txtOutDir.Text = Path.GetFullPath(d); };
            _chkInPlace.CheckedChanged += (s, e) => { _txtOutDir.Enabled = !_chkInPlace.Checked; _btnPickOut.Enabled = !_chkInPlace.Checked; };

            var l3 = new Label { Location = new Point(16, 136), Size = new Size(80, 22), Text = "混淆算法:", ForeColor = UiTheme.TextSub };
            _cboMethod = new ComboBox { Location = new Point(100, 133), Size = new Size(250, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboMethod.Items.AddRange(new object[]
            {
                "JIGSAW — 拼图网格置乱（速度极快）",
                "HILBERT — 希尔伯特曲线像素置换（安全）",
                "XOR_NOISE — 像素流密钥异或加密",
                "SCANLINE — 扫描线行/列置换"
            });
            _cboMethod.SelectedIndex = 0;

            var lGrid = new Label { Location = new Point(366, 136), Size = new Size(64, 22), Text = "网格数:", ForeColor = UiTheme.TextSub };
            _numGridSize = new NumericUpDown { Location = new Point(432, 133), Size = new Size(62, 24), Minimum = 2, Maximum = 512, Value = 60 };
            _cboOrient = new ComboBox { Location = new Point(500, 133), Size = new Size(84, 24), DropDownStyle = ComboBoxStyle.DropDownList, Enabled = false };
            _cboOrient.Items.AddRange(new object[] { "水平行", "垂直列" });
            _cboOrient.SelectedIndex = 0;

            _cboMethod.SelectedIndexChanged += (s, e) =>
            {
                _numGridSize.Enabled = (_cboMethod.SelectedIndex == 0);
                _cboOrient.Enabled = (_cboMethod.SelectedIndex == 3);
            };

            var lSeed = new Label { Location = new Point(16, 168), Size = new Size(80, 22), Text = "密钥种子:", ForeColor = UiTheme.TextSub };
            _txtSeed = new TextBox { Location = new Point(100, 166), Size = new Size(410, 24), UseSystemPasswordChar = true, Text = "ContextToolbox-ImageSeed" };
            _chkShowSeed = new CheckBox { Location = new Point(518, 168), Size = new Size(66, 20), Text = "显示", ForeColor = UiTheme.TextSub };
            _chkShowSeed.CheckedChanged += (s, e) => _txtSeed.UseSystemPasswordChar = !_chkShowSeed.Checked;

            _chkOpenAfter = new CheckBox { Location = new Point(100, 198), Size = new Size(240, 22), Checked = false, Text = "处理完成后自动打开输出目录" };

            var lblTip = new Label
            {
                Location = new Point(16, 226),
                Size = new Size(564, 56),
                BackColor = Color.FromArgb(248, 250, 252),
                BorderStyle = BorderStyle.FixedSingle,
                Padding = new Padding(8, 5, 8, 5),
                Font = UiTheme.FontRegular(8.1F),
                ForeColor = UiTheme.TextSub,
                Text = "说明：每次混淆/解混淆都会自动记录到 SQLite 台账（toolbox_audit.db），忘记密钥或算法时点击左下角「📜 历史与密钥查询」即可一键找回并回填参数。"
            };

            card.Controls.AddRange(new Control[]
            {
                lblH, l1, _txtInput, bPickF, bPickD, _chkInPlace, l2, _txtOutDir, _btnPickOut,
                l3, _cboMethod, lGrid, _numGridSize, _cboOrient, lSeed, _txtSeed, _chkShowSeed, _chkOpenAfter, lblTip
            });

            _btnHistory = UiTheme.CreateButton("📜 历史与密钥查询", 14, 320, 146, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnHistory.Click += OnOpenHistoryDialog;

            _lblStatus = new Label { Location = new Point(170, 326), Size = new Size(192, 24), Font = UiTheme.FontRegular(8.6F), ForeColor = UiTheme.TextSub, Text = "就绪" };
            _btnObf = UiTheme.CreateButton("🔒 执行混淆", 368, 320, 114, 34, UiTheme.Primary, Color.White, true);
            _btnObf.Click += (s, e) => RunProcessAsync(true);

            _btnDeobf = UiTheme.CreateButton("🔓 执行解混淆", 492, 320, 118, 34, UiTheme.Success, Color.White, true);
            _btnDeobf.Click += (s, e) => RunProcessAsync(false);

            Controls.AddRange(new Control[] { card, _btnHistory, _lblStatus, _btnObf, _btnDeobf });
        }

        void UpdateInputText()
        {
            _txtInput.Text = _inputs.Count == 0
                ? "请选择图片..."
                : (_inputs.Count == 1 ? _inputs[0] : string.Format("已选 {0} 张图片（首个：{1}）", _inputs.Count, Path.GetFileName(_inputs[0])));
            if (_inputs.Count > 0)
                _txtOutDir.Text = Path.GetDirectoryName(_inputs[0]);
        }

        static string BuildOutputPngPath(string srcPath, string customOutDir, bool inPlace, bool obfuscate)
        {
            string dir = inPlace ? Path.GetDirectoryName(srcPath) : customOutDir;
            if (string.IsNullOrEmpty(dir)) dir = Path.GetDirectoryName(srcPath) ?? ".";
            Directory.CreateDirectory(dir);

            string stem = Path.GetFileNameWithoutExtension(srcPath);
            if (!obfuscate)
            {
                // 还原时自动剥离上次生成的 _混淆_yyyyMMdd_HHmmss 后缀，保持文件名清爽
                stem = System.Text.RegularExpressions.Regex.Replace(stem, @"_混淆_\d{8}_\d{6}(_\d+)?$", "");
            }
            string ts = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string tag = obfuscate ? "混淆" : "还原";
            string candidate = Path.Combine(dir, string.Format("{0}_{1}_{2}.png", stem, tag, ts));
            int seq = 1;
            while (File.Exists(candidate))
            {
                candidate = Path.Combine(dir, string.Format("{0}_{1}_{2}_{3}.png", stem, tag, ts, seq++));
            }
            return candidate;
        }

        static string MethodNameByIndex(int m)
        {
            switch (m)
            {
                case 0: return "JIGSAW";
                case 1: return "HILBERT";
                case 2: return "XOR_NOISE";
                case 3: return "SCANLINE";
                default: return "JIGSAW";
            }
        }

        void OnOpenHistoryDialog(object sender, EventArgs e)
        {
            using (var dlg = new Form
            {
                Text = "📜 图片混淆 SQLite 历史与密钥台账 — " + AppPaths.AuditDbPath,
                ClientSize = new Size(820, 440),
                StartPosition = FormStartPosition.CenterParent,
                MinimumSize = new Size(700, 360)
            })
            {
                UiTheme.ApplyFormBase(dlg);
                var txtSearch = new TextBox { Location = new Point(12, 12), Size = new Size(320, 24) };
                UiTheme.SetPlaceholder(txtSearch, "按文件名 / 算法 / 密钥搜索...");
                var btnSearch = UiTheme.CreateButton("🔍 查询", 340, 11, 78, 26, UiTheme.Primary, Color.White, true);
                var btnApply = UiTheme.CreateButton("⚡ 回填参数与密钥到主窗", 428, 11, 174, 26, UiTheme.SuccessSoft, UiTheme.Success, true);
                var btnCopySeed = UiTheme.CreateButton("📋 复制密钥", 610, 11, 96, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);

                var lv = new DoubleBufferedListView
                {
                    Location = new Point(12, 46),
                    Size = new Size(796, 382),
                    Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                    View = View.Details,
                    FullRowSelect = true,
                    GridLines = true,
                    MultiSelect = false
                };
                lv.Columns.Add("时间", 136);
                lv.Columns.Add("操作", 64);
                lv.Columns.Add("算法 / 参数", 130);
                lv.Columns.Add("密钥种子", 160);
                lv.Columns.Add("输出文件", 290);

                Action reload = () =>
                {
                    lv.BeginUpdate();
                    lv.Items.Clear();
                    var rows = AuditLedgerStore.QueryRecent("image_obfuscator", txtSearch.Text, 200);
                    foreach (var r in rows)
                    {
                        var lvi = new ListViewItem(r.CreatedAt) { Tag = r };
                        lvi.SubItems.Add(r.Action == "obfuscate" ? "混淆" : "还原");
                        lvi.SubItems.Add(r.Algorithm + (string.IsNullOrEmpty(r.ParamInfo) ? "" : (" (" + r.ParamInfo + ")")));
                        lvi.SubItems.Add(r.SecretSeed);
                        lvi.SubItems.Add(Path.GetFileName(r.OutputPath) + "  [" + Path.GetDirectoryName(r.OutputPath) + "]");
                        lv.Items.Add(lvi);
                    }
                    lv.EndUpdate();
                };

                btnSearch.Click += (s2, e2) => reload();
                txtSearch.KeyDown += (s2, e2) => { if (e2.KeyCode == Keys.Enter) reload(); };
                btnCopySeed.Click += (s2, e2) =>
                {
                    if (lv.SelectedItems.Count == 0) return;
                    var rec = lv.SelectedItems[0].Tag as AuditRecord;
                    if (rec != null) { UiTheme.CopyTextSafe(rec.SecretSeed); ModernDialog.Show(dlg, "已复制", "密钥种子已复制到剪贴板。", ModernDialogType.Success); }
                };
                btnApply.Click += (s2, e2) =>
                {
                    if (lv.SelectedItems.Count == 0) return;
                    var rec = lv.SelectedItems[0].Tag as AuditRecord;
                    if (rec == null) return;
                    _txtSeed.Text = rec.SecretSeed ?? "";
                    if (rec.Algorithm == "HILBERT") _cboMethod.SelectedIndex = 1;
                    else if (rec.Algorithm == "XOR_NOISE") _cboMethod.SelectedIndex = 2;
                    else if (rec.Algorithm == "SCANLINE") _cboMethod.SelectedIndex = 3;
                    else _cboMethod.SelectedIndex = 0;
                    if (!string.IsNullOrEmpty(rec.ParamInfo))
                    {
                        if (rec.ParamInfo.StartsWith("grid="))
                        {
                            int g;
                            if (int.TryParse(rec.ParamInfo.Substring(5), out g) && g >= 2 && g <= 512)
                                _numGridSize.Value = g;
                        }
                        else if (rec.ParamInfo.Contains("vertical")) _cboOrient.SelectedIndex = 1;
                        else if (rec.ParamInfo.Contains("horizontal")) _cboOrient.SelectedIndex = 0;
                    }
                    dlg.Close();
                };
                lv.DoubleClick += (s2, e2) => btnApply.PerformClick();

                dlg.Controls.AddRange(new Control[] { txtSearch, btnSearch, btnApply, btnCopySeed, lv });
                reload();
                dlg.ShowDialog(this);
            }
        }

        void RunProcessAsync(bool obfuscate)
        {
            if (_inputs.Count == 0) { ModernDialog.Show(this, "请选择图片", "请先添加至少一张图片或选择文件夹。", ModernDialogType.Warning); return; }
            string seed = _txtSeed.Text ?? "";
            if (string.IsNullOrEmpty(seed)) { ModernDialog.Show(this, "密钥为空", "请输入用于确定性置乱的密钥种子。", ModernDialogType.Warning); return; }

            bool inPlace = _chkInPlace.Checked;
            string customOutDir = (_txtOutDir.Text ?? "").Trim();
            if (!inPlace && string.IsNullOrEmpty(customOutDir)) customOutDir = Path.GetDirectoryName(_inputs[0]);

            int method = _cboMethod.SelectedIndex;
            string algoName = MethodNameByIndex(method);
            int grid = (int)_numGridSize.Value;
            bool vertical = (_cboOrient.SelectedIndex == 1);
            string paramInfo = method == 0 ? ("grid=" + grid) : (method == 3 ? (vertical ? "vertical" : "horizontal") : "");
            bool openAfter = _chkOpenAfter.Checked;
            var list = new List<string>(_inputs);

            _btnObf.Enabled = _btnDeobf.Enabled = false;
            _lblStatus.Text = string.Format("正在{0} {1} 张图片...", obfuscate ? "混淆" : "解混淆", list.Count);

            ThreadPool.QueueUserWorkItem(_ =>
            {
                int ok = 0, fail = 0;
                string lastErr = "";
                string lastOutDir = "";
                string lastOutFile = "";
                foreach (string src in list)
                {
                    string outPng = BuildOutputPngPath(src, customOutDir, inPlace, obfuscate);
                    try
                    {
                        ProcessOneFile(src, outPng, obfuscate, method, seed, grid, vertical);
                        AuditLedgerStore.Record("image_obfuscator", obfuscate ? "obfuscate" : "deobfuscate",
                            src, outPng, algoName, paramInfo, seed, "ok", "");
                        lastOutDir = Path.GetDirectoryName(outPng);
                        lastOutFile = outPng;
                        ok++;
                    }
                    catch (Exception ex)
                    {
                        AuditLedgerStore.Record("image_obfuscator", obfuscate ? "obfuscate" : "deobfuscate",
                            src, outPng, algoName, paramInfo, seed, "error", ex.Message);
                        fail++;
                        lastErr = ex.Message;
                    }
                }
                if (openAfter && ok > 0 && !string.IsNullOrEmpty(lastOutDir))
                {
                    try { Process.Start("explorer.exe", "\"" + lastOutDir + "\""); } catch { }
                }
                BeginInvoke((Action)(() =>
                {
                    _btnObf.Enabled = _btnDeobf.Enabled = true;
                    _lblStatus.ForeColor = fail == 0 ? UiTheme.Success : UiTheme.Warning;
                    _lblStatus.Text = string.Format("完成：成功 {0} 张，失败 {1} 张", ok, fail);
                    ModernDialog.Show(this, fail == 0 ? "✔ 图片处理完成（已记入 SQLite 密钥台账）" : "部分处理失败",
                        string.Format("最新输出：{0}\r\n成功：{1} 张   失败：{2} 张{3}",
                            string.IsNullOrEmpty(lastOutFile) ? lastOutDir : lastOutFile,
                            ok, fail, string.IsNullOrEmpty(lastErr) ? "" : ("\r\n" + lastErr)),
                        fail == 0 ? ModernDialogType.Success : ModernDialogType.Warning, lastOutFile);
                }));
            });
        }

        static void ProcessOneFile(string srcPath, string outPngPath, bool obf, int method, string seed, int gridSize, bool vertical)
        {
            string origMeta = obf ? null : ReadPngTextChunk(srcPath, "OriginalSize");
            using (var srcBmp = new Bitmap(srcPath))
            using (var argb = Ensure32bpp(srcBmp))
            {
                Bitmap resBmp;
                string metaToWrite = null;

                if (method == 0) // JIGSAW
                {
                    if (obf)
                    {
                        metaToWrite = argb.Width + "," + argb.Height;
                        int bw = (argb.Width + gridSize - 1) / gridSize;
                        int bh = (argb.Height + gridSize - 1) / gridSize;
                        resBmp = TransformJigsaw(argb, gridSize, bw, bh, bw * gridSize, bh * gridSize, seed, true);
                    }
                    else
                    {
                        int ow, oh;
                        ParseOriginalSize(origMeta, argb.Width, argb.Height, out ow, out oh);
                        int bw = argb.Width / gridSize;
                        int bh = argb.Height / gridSize;
                        if (bw <= 0 || bh <= 0 || argb.Width % gridSize != 0 || argb.Height % gridSize != 0)
                            throw new Exception("图像尺寸与 grid_size=" + gridSize + " 不匹配。");
                        using (var unp = TransformJigsaw(argb, gridSize, bw, bh, argb.Width, argb.Height, seed, false))
                            resBmp = CropBitmap(unp, 0, 0, Math.Min(ow, unp.Width), Math.Min(oh, unp.Height));
                    }
                }
                else if (method == 1) // HILBERT
                {
                    if (obf)
                    {
                        metaToWrite = argb.Width + "," + argb.Height;
                        int side = 1;
                        int mx = Math.Max(argb.Width, argb.Height);
                        while (side < mx) side <<= 1;
                        using (var pad = new Bitmap(side, side, PixelFormat.Format32bppArgb))
                        {
                            using (var g = Graphics.FromImage(pad))
                            {
                                g.Clear(Color.Transparent);
                                g.DrawImageUnscaled(argb, (side - argb.Width) / 2, (side - argb.Height) / 2);
                            }
                            resBmp = TransformHilbert(pad, side, true);
                        }
                    }
                    else
                    {
                        int side = argb.Width;
                        if (side != argb.Height || (side & (side - 1)) != 0 || side == 0)
                            throw new Exception("希尔伯特解混淆要求宽高相等且为 2 的幂次。");
                        using (var unp = TransformHilbert(argb, side, false))
                        {
                            int ow, oh;
                            ParseOriginalSize(origMeta, side, side, out ow, out oh);
                            resBmp = CropBitmap(unp, (side - ow) / 2, (side - oh) / 2, Math.Min(ow, side), Math.Min(oh, side));
                        }
                    }
                }
                else if (method == 2) // XOR_NOISE
                {
                    resBmp = TransformXor(argb, seed);
                }
                else // SCANLINE
                {
                    resBmp = TransformScanline(argb, seed, vertical, obf);
                }

                using (resBmp)
                {
                    using (var ms = new MemoryStream())
                    {
                        resBmp.Save(ms, ImageFormat.Png);
                        byte[] pngBytes = ms.ToArray();
                        if (!string.IsNullOrEmpty(metaToWrite))
                            pngBytes = InjectPngTextChunk(pngBytes, "OriginalSize", metaToWrite);
                        File.WriteAllBytes(outPngPath, pngBytes);
                    }
                }
            }
        }

        static Bitmap Ensure32bpp(Bitmap src)
        {
            if (src.PixelFormat == PixelFormat.Format32bppArgb) return (Bitmap)src.Clone();
            var dst = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(dst)) g.DrawImage(src, 0, 0, src.Width, src.Height);
            return dst;
        }

        static Bitmap CropBitmap(Bitmap src, int x, int y, int w, int h)
        {
            var dst = new Bitmap(Math.Max(1, w), Math.Max(1, h), PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(dst))
                g.DrawImage(src, new Rectangle(0, 0, w, h), new Rectangle(x, y, w, h), GraphicsUnit.Pixel);
            return dst;
        }

        static Bitmap TransformJigsaw(Bitmap src, int grid, int bw, int bh, int canvasW, int canvasH, string seed, bool forward)
        {
            int count = grid * grid;
            int[] map = BuildShuffleMap(seed, count, forward);
            using (var padded = (src.Width == canvasW && src.Height == canvasH) ? (Bitmap)src.Clone() : new Bitmap(canvasW, canvasH, PixelFormat.Format32bppArgb))
            {
                if (padded.Width != src.Width || padded.Height != src.Height)
                    using (var g = Graphics.FromImage(padded)) { g.Clear(Color.Transparent); g.DrawImageUnscaled(src, 0, 0); }

                byte[] sBytes = LockBytes(padded);
                byte[] dBytes = new byte[sBytes.Length];
                int stride = canvasW * 4;

                for (int i = 0; i < count; i++)
                {
                    int srcIdx = i, dstIdx = map[i];
                    int sr = srcIdx / grid, sc = srcIdx % grid;
                    int tr = dstIdx / grid, tc = dstIdx % grid;
                    for (int row = 0; row < bh; row++)
                    {
                        int sOff = (sr * bh + row) * stride + sc * bw * 4;
                        int dOff = (tr * bh + row) * stride + tc * bw * 4;
                        Buffer.BlockCopy(sBytes, sOff, dBytes, dOff, bw * 4);
                    }
                }
                return BytesToBitmap(canvasW, canvasH, dBytes);
            }
        }

        static Bitmap TransformHilbert(Bitmap src, int n, bool forward)
        {
            byte[] sBytes = LockBytes(src);
            byte[] dBytes = new byte[sBytes.Length];
            int total = n * n;
            for (int d = 0; d < total; d++)
            {
                int hx, hy;
                D2Xy(n, d, out hx, out hy);
                int rx = d % n, ry = d / n;
                int sOff = (forward ? (hy * n + hx) : (ry * n + rx)) * 4;
                int dOff = (forward ? (ry * n + rx) : (hy * n + hx)) * 4;
                Buffer.BlockCopy(sBytes, sOff, dBytes, dOff, 4);
            }
            return BytesToBitmap(n, n, dBytes);
        }

        static void D2Xy(int n, int d, out int x, out int y)
        {
            x = y = 0;
            int t = d;
            for (int s = 1; s < n; s <<= 1)
            {
                int rx = 1 & (t / 2);
                int ry = 1 & (t ^ rx);
                if (ry == 0)
                {
                    if (rx == 1) { x = s - 1 - x; y = s - 1 - y; }
                    int tmp = x; x = y; y = tmp;
                }
                x += s * rx;
                y += s * ry;
                t /= 4;
            }
        }

        static Bitmap TransformXor(Bitmap src, string seed)
        {
            byte[] px = LockBytes(src);
            ulong state = SeedToU64(seed);
            for (int i = 0; i < px.Length; i += 4)
            {
                ulong r = NextSplitMix64(ref state);
                px[i]     ^= (byte)(r & 0xFF);
                px[i + 1] ^= (byte)((r >> 8) & 0xFF);
                px[i + 2] ^= (byte)((r >> 16) & 0xFF);
                // px[i + 3] Alpha 保留
            }
            return BytesToBitmap(src.Width, src.Height, px);
        }

        static Bitmap TransformScanline(Bitmap src, string seed, bool vertical, bool forward)
        {
            int w = src.Width, h = src.Height;
            int count = vertical ? w : h;
            int[] map = BuildShuffleMap(seed, count, forward);
            byte[] sBytes = LockBytes(src);
            byte[] dBytes = new byte[sBytes.Length];
            int stride = w * 4;

            if (!vertical)
            {
                for (int y = 0; y < h; y++)
                    Buffer.BlockCopy(sBytes, y * stride, dBytes, map[y] * stride, stride);
            }
            else
            {
                for (int y = 0; y < h; y++)
                {
                    int rowOff = y * stride;
                    for (int x = 0; x < w; x++)
                        Buffer.BlockCopy(sBytes, rowOff + x * 4, dBytes, rowOff + map[x] * 4, 4);
                }
            }
            return BytesToBitmap(w, h, dBytes);
        }

        static byte[] LockBytes(Bitmap bmp)
        {
            var bd = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                byte[] buf = new byte[Math.Abs(bd.Stride) * bmp.Height];
                Marshal.Copy(bd.Scan0, buf, 0, buf.Length);
                return buf;
            }
            finally { bmp.UnlockBits(bd); }
        }

        static Bitmap BytesToBitmap(int w, int h, byte[] buf)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try { Marshal.Copy(buf, 0, bd.Scan0, buf.Length); }
            finally { bmp.UnlockBits(bd); }
            return bmp;
        }

        static ulong SeedToU64(string seed)
        {
            using (var sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(seed ?? ""));
                return BitConverter.ToUInt64(h, 0);
            }
        }

        static ulong NextSplitMix64(ref ulong x)
        {
            ulong z = (x += 0x9E3779B97F4A7C15UL);
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }

        static int[] BuildShuffleMap(string seed, int count, bool forward)
        {
            int[] shuf = new int[count];
            for (int i = 0; i < count; i++) shuf[i] = i;
            ulong st = SeedToU64(seed);
            for (int i = count - 1; i > 0; i--)
            {
                int j = (int)(NextSplitMix64(ref st) % (ulong)(i + 1));
                int tmp = shuf[i]; shuf[i] = shuf[j]; shuf[j] = tmp;
            }
            if (forward) return shuf;
            int[] inv = new int[count];
            for (int i = 0; i < count; i++) inv[shuf[i]] = i;
            return inv;
        }

        static void ParseOriginalSize(string meta, int fallbackW, int fallbackH, out int w, out int h)
        {
            w = fallbackW; h = fallbackH;
            if (string.IsNullOrEmpty(meta)) return;
            var sp = meta.Split(',');
            int tw, th;
            if (sp.Length == 2 && int.TryParse(sp[0].Trim(), out tw) && int.TryParse(sp[1].Trim(), out th) && tw > 0 && th > 0)
            {
                w = tw; h = th;
            }
        }

        static byte[] InjectPngTextChunk(byte[] png, string key, string val)
        {
            if (png == null || png.Length < 12) return png;
            byte[] keyBytes = Encoding.ASCII.GetBytes(key);
            byte[] valBytes = Encoding.UTF8.GetBytes(val);
            byte[] data = new byte[keyBytes.Length + 1 + valBytes.Length];
            Buffer.BlockCopy(keyBytes, 0, data, 0, keyBytes.Length);
            data[keyBytes.Length] = 0;
            Buffer.BlockCopy(valBytes, 0, data, keyBytes.Length + 1, valBytes.Length);

            int insertPos = png.Length - 12; // before IEND (4 len + 4 "IEND" + 4 CRC)
            using (var ms = new MemoryStream(png.Length + data.Length + 12))
            {
                ms.Write(png, 0, insertPos);
                WriteBeU32(ms, (uint)data.Length);
                byte[] type = Encoding.ASCII.GetBytes("tEXt");
                ms.Write(type, 0, 4);
                ms.Write(data, 0, data.Length);
                uint crc = ComputeCrc32(type, data);
                WriteBeU32(ms, crc);
                ms.Write(png, insertPos, 12);
                return ms.ToArray();
            }
        }

        static string ReadPngTextChunk(string path, string key)
        {
            try
            {
                byte[] png = File.ReadAllBytes(path);
                if (png.Length < 16 || png[0] != 0x89 || png[1] != 0x50) return null;
                int pos = 8;
                while (pos + 12 <= png.Length)
                {
                    uint len = ((uint)png[pos] << 24) | ((uint)png[pos + 1] << 16) | ((uint)png[pos + 2] << 8) | png[pos + 3];
                    string type = Encoding.ASCII.GetString(png, pos + 4, 4);
                    if (pos + 12 + len > png.Length) break;
                    if (type == "tEXt")
                    {
                        int nul = Array.IndexOf<byte>(png, 0, pos + 8, (int)len);
                        if (nul > pos + 8)
                        {
                            string k = Encoding.ASCII.GetString(png, pos + 8, nul - (pos + 8));
                            if (string.Equals(k, key, StringComparison.Ordinal))
                                return Encoding.UTF8.GetString(png, nul + 1, (pos + 8 + (int)len) - (nul + 1));
                        }
                    }
                    if (type == "IEND") break;
                    pos += 12 + (int)len;
                }
            }
            catch { }
            return null;
        }

        static void WriteBeU32(Stream s, uint v)
        {
            s.WriteByte((byte)((v >> 24) & 0xFF));
            s.WriteByte((byte)((v >> 16) & 0xFF));
            s.WriteByte((byte)((v >> 8) & 0xFF));
            s.WriteByte((byte)(v & 0xFF));
        }

        static uint ComputeCrc32(byte[] a, byte[] b)
        {
            uint crc = 0xFFFFFFFFU;
            foreach (byte bt in a) { crc ^= bt; for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320U : (crc >> 1); }
            foreach (byte bt in b) { crc ^= bt; for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320U : (crc >> 1); }
            return ~crc;
        }
    }
}
