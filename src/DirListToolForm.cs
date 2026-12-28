// DirListToolForm.cs
// 生成目录清单（原生 C# 零依赖实现：支持彩色热力图交互 HTML / Excel 兼容 CSV / Markdown）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ContextToolbox
{
    internal class DirListToolForm : Form
    {
        internal class DirEntryRow
        {
            public string Name;
            public string Type;
            public bool IsDir;
            public long SizeBytes;
            public DateTime Created;
            public DateTime Modified;
            public string FullPath;
            public string ParentDir;
            public string Ext;
        }

        string _targetDir;
        TextBox _txtDir, _txtOutDir;
        CheckBox _chkIncludeDirs, _chkRecursive, _chkCalcDirSize, _chkHeatmap, _chkOpenAfter;
        ComboBox _cboFormat;
        Label _lblStatus;
        Button _btnRun;

        public DirListToolForm(string dir)
        {
            _targetDir = (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) ? Path.GetFullPath(dir) : "";
            InitializeUi();
        }

        void InitializeUi()
        {
            DoubleBuffered = true;
            UiTheme.ApplyFormBase(this);
            Text = "📊 生成目录清单（彩色热力图 HTML / CSV / Markdown）";
            Size = new Size(640, 400);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            var card = new Panel { Location = new Point(14, 14), Size = new Size(596, 284), BackColor = UiTheme.CardBg };
            card.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card.ClientRectangle, UiTheme.CardBorder, 6);

            var lblH = new Label { Location = new Point(16, 12), Size = new Size(560, 22), Font = UiTheme.FontBold(10F), ForeColor = UiTheme.Primary, Text = "扫描目录并导出结构化文件大小分布清单" };

            var l1 = new Label { Location = new Point(16, 46), Size = new Size(80, 22), Text = "扫描目录:", ForeColor = UiTheme.TextSub };
            _txtDir = new TextBox { Location = new Point(100, 44), Size = new Size(388, 24), ReadOnly = true, Text = string.IsNullOrEmpty(_targetDir) ? "请选择要扫描的目录..." : _targetDir };
            var bPick1 = UiTheme.CreateButton("浏览...", 496, 43, 84, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            bPick1.Click += (s, e) => { string d = FolderPicker.PickFolder("选择要生成清单的目录"); if (!string.IsNullOrEmpty(d)) _txtDir.Text = _targetDir = Path.GetFullPath(d); };

            string defaultOut = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var l2 = new Label { Location = new Point(16, 80), Size = new Size(80, 22), Text = "输出目录:", ForeColor = UiTheme.TextSub };
            _txtOutDir = new TextBox { Location = new Point(100, 78), Size = new Size(388, 24), Text = defaultOut };
            var bPick2 = UiTheme.CreateButton("浏览...", 496, 77, 84, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            bPick2.Click += (s, e) => { string d = FolderPicker.PickFolder("选择导出目录"); if (!string.IsNullOrEmpty(d)) _txtOutDir.Text = Path.GetFullPath(d); };

            _chkIncludeDirs = new CheckBox { Location = new Point(18, 118), Size = new Size(168, 22), Checked = true, Text = "包含子文件夹条目" };
            _chkRecursive   = new CheckBox { Location = new Point(196, 118), Size = new Size(180, 22), Checked = true, Text = "递归扫描全部层级" };
            _chkCalcDirSize = new CheckBox { Location = new Point(386, 118), Size = new Size(192, 22), Checked = true, Text = "统计文件夹累计大小" };
            _chkHeatmap     = new CheckBox { Location = new Point(18, 150), Size = new Size(260, 22), Checked = true, Text = "开启文件大小热力图与类型着色" };
            _chkOpenAfter   = new CheckBox { Location = new Point(296, 150), Size = new Size(220, 22), Checked = true, Text = "生成后立即打开查看" };

            var lFmt = new Label { Location = new Point(16, 188), Size = new Size(80, 22), Text = "导出格式:", ForeColor = UiTheme.TextSub };
            _cboFormat = new ComboBox { Location = new Point(100, 185), Size = new Size(480, 24), DropDownStyle = ComboBoxStyle.DropDownList };
            _cboFormat.Items.AddRange(new object[]
            {
                "彩色交互 HTML 清单（内置热力图 · 搜索 · 表头排序 · 浏览器即开）",
                "CSV 表格文件（UTF-8 BOM · Excel 直接打开不乱码）",
                "Markdown 文档（.md · 便于粘贴笔记与文档）"
            });
            _cboFormat.SelectedIndex = 0;

            var lblTip = new Label { Location = new Point(16, 222), Size = new Size(564, 44), Font = UiTheme.FontRegular(8.2F), ForeColor = UiTheme.TextSub, Text = "类型着色规则：视频(蓝)、图片(橙)、文档(绿)、音频(紫)、压缩包(红)；HTML 支持按体积、修改日期实时排序与关键词筛选。" };

            card.Controls.AddRange(new Control[]
            {
                lblH, l1, _txtDir, bPick1, l2, _txtOutDir, bPick2,
                _chkIncludeDirs, _chkRecursive, _chkCalcDirSize, _chkHeatmap, _chkOpenAfter, lFmt, _cboFormat, lblTip
            });

            _lblStatus = new Label { Location = new Point(16, 314), Size = new Size(410, 24), Font = UiTheme.FontRegular(8.8F), ForeColor = UiTheme.TextSub, Text = "就绪" };
            _btnRun = UiTheme.CreateButton("▶ 生成目录清单", 446, 308, 164, 34, UiTheme.Primary, Color.White, true);
            _btnRun.Click += OnGenerateClick;

            Controls.AddRange(new Control[] { card, _lblStatus, _btnRun });
        }

        void OnGenerateClick(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(_targetDir) || !Directory.Exists(_targetDir))
            {
                ModernDialog.Show(this, "目录无效", "请先选择一个有效的扫描目录。", ModernDialogType.Warning);
                return;
            }
            string outDir = (_txtOutDir.Text ?? "").Trim();
            if (string.IsNullOrEmpty(outDir)) outDir = _targetDir;
            Directory.CreateDirectory(outDir);

            bool incDirs = _chkIncludeDirs.Checked;
            bool rec = _chkRecursive.Checked;
            bool calcDir = _chkCalcDirSize.Checked;
            bool heatmap = _chkHeatmap.Checked;
            bool openAfter = _chkOpenAfter.Checked;
            int fmt = _cboFormat.SelectedIndex;

            _btnRun.Enabled = false;
            _lblStatus.Text = "正在高速扫描目录树并统计体积...";

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var rows = new List<DirEntryRow>();
                    var sizeCache = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                    ScanDir(_targetDir, incDirs, rec, calcDir, rows, sizeCache);

                    string stem = Path.GetFileName(_targetDir.TrimEnd('\\'));
                    if (string.IsNullOrEmpty(stem)) stem = "DriveRoot";
                    string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                    string ext = fmt == 0 ? ".html" : (fmt == 1 ? ".csv" : ".md");
                    string outFile = Path.Combine(outDir, string.Format("{0}_目录清单_{1}{2}", stem, stamp, ext));

                    if (fmt == 0) WriteHtmlReport(outFile, _targetDir, rows, heatmap);
                    else if (fmt == 1) WriteCsvReport(outFile, rows);
                    else WriteMarkdownReport(outFile, _targetDir, rows);

                    if (openAfter)
                    {
                        try { Process.Start(new ProcessStartInfo(outFile) { UseShellExecute = true }); } catch { }
                    }

                    BeginInvoke((Action)(() =>
                    {
                        _btnRun.Enabled = true;
                        _lblStatus.ForeColor = UiTheme.Success;
                        _lblStatus.Text = string.Format("✔ 已导出 {0} 条记录：{1}", rows.Count, Path.GetFileName(outFile));
                        ModernDialog.Show(this, "✔ 目录清单已生成", "导出文件：\r\n" + outFile + "\r\n共统计 " + rows.Count + " 项。", ModernDialogType.Success, outFile);
                    }));
                }
                catch (Exception ex)
                {
                    BeginInvoke((Action)(() =>
                    {
                        _btnRun.Enabled = true;
                        _lblStatus.ForeColor = UiTheme.Danger;
                        _lblStatus.Text = "失败：" + ex.Message;
                        ModernDialog.Show(this, "生成失败", ex.Message, ModernDialogType.Error);
                    }));
                }
            });
        }

        static long ScanDir(string dir, bool incDirs, bool rec, bool calcDirSize, List<DirEntryRow> rows, Dictionary<string, long> dirSizeCache)
        {
            long sum = 0;
            try
            {
                foreach (string d in Directory.GetDirectories(dir))
                {
                    var di = new DirectoryInfo(d);
                    long dSize = 0;
                    if (rec)
                    {
                        dSize = ScanDir(d, incDirs, true, calcDirSize, rows, dirSizeCache);
                    }
                    else if (calcDirSize)
                    {
                        dSize = ComputeSubtreeSize(d);
                    }

                    if (incDirs)
                    {
                        rows.Add(new DirEntryRow
                        {
                            Name = di.Name,
                            Type = "文件夹",
                            IsDir = true,
                            SizeBytes = dSize,
                            Created = di.CreationTime,
                            Modified = di.LastWriteTime,
                            FullPath = di.FullName,
                            ParentDir = Path.GetDirectoryName(di.FullName) ?? "",
                            Ext = ""
                        });
                    }
                    sum += dSize;
                }

                foreach (string f in Directory.GetFiles(dir))
                {
                    var fi = new FileInfo(f);
                    long sz = fi.Length;
                    sum += sz;
                    string e = fi.Extension.ToLowerInvariant();
                    rows.Add(new DirEntryRow
                    {
                        Name = fi.Name,
                        Type = string.IsNullOrEmpty(e) ? "文件" : e.TrimStart('.').ToUpperInvariant(),
                        IsDir = false,
                        SizeBytes = sz,
                        Created = fi.CreationTime,
                        Modified = fi.LastWriteTime,
                        FullPath = fi.FullName,
                        ParentDir = fi.DirectoryName ?? "",
                        Ext = e
                    });
                }
            }
            catch { }
            return sum;
        }

        static long ComputeSubtreeSize(string dir)
        {
            long s = 0;
            try
            {
                foreach (string f in Directory.GetFiles(dir)) { try { s += new FileInfo(f).Length; } catch { } }
                foreach (string d in Directory.GetDirectories(dir)) s += ComputeSubtreeSize(d);
            }
            catch { }
            return s;
        }

        static string GetTypeColorHex(string ext, bool isDir)
        {
            if (isDir) return "#0d9488";
            switch (ext)
            {
                case ".mp4": case ".avi": case ".mkv": case ".mov": case ".flv": case ".webm": return "#0000ff";
                case ".jpg": case ".jpeg": case ".png": case ".gif": case ".bmp": case ".webp": return "#ff8c00";
                case ".doc": case ".docx": case ".pdf": case ".txt": case ".xlsx": case ".xls": case ".ppt": case ".pptx": case ".md": case ".csv": return "#008000";
                case ".mp3": case ".wav": case ".flac": case ".aac": case ".ogg": return "#800080";
                case ".zip": case ".rar": case ".7z": case ".tar": case ".gz": return "#ff0000";
                default: return "#1f2937";
            }
        }

        static string GetHeatmapBg(long size, long maxSize)
        {
            if (maxSize <= 0 || size <= 0) return "";
            double ratio = Math.Min(1.0, Math.Sqrt((double)size / maxSize));
            // 绿 (63,191,127) -> 黄 (255,235,156) -> 红 (248,105,107)
            int r, g, b;
            if (ratio < 0.5)
            {
                double t = ratio * 2;
                r = (int)(200 + (255 - 200) * t);
                g = (int)(242 + (235 - 242) * t);
                b = (int)(216 + (156 - 216) * t);
            }
            else
            {
                double t = (ratio - 0.5) * 2;
                r = (int)(255 + (248 - 255) * t);
                g = (int)(235 + (135 - 235) * t);
                b = (int)(156 + (137 - 156) * t);
            }
            return string.Format("background-color:rgb({0},{1},{2});", r, g, b);
        }

        static void WriteHtmlReport(string outFile, string rootDir, List<DirEntryRow> rows, bool heatmap)
        {
            long maxSz = 0;
            long totalFileBytes = 0;
            int fileCount = 0, dirCount = 0;
            foreach (var r in rows)
            {
                if (r.IsDir) dirCount++; else { fileCount++; totalFileBytes += r.SizeBytes; }
                if (r.SizeBytes > maxSz) maxSz = r.SizeBytes;
            }

            var sb = new StringBuilder();
            sb.AppendLine("<!DOCTYPE html><html lang='zh-CN'><head><meta charset='utf-8'>");
            sb.AppendLine("<title>目录清单 - " + WebUtility.HtmlEncode(Path.GetFileName(rootDir)) + "</title>");
            sb.AppendLine("<style>");
            sb.AppendLine("body{font-family:'Microsoft YaHei UI',Segoe UI,sans-serif;background:#f4f6f9;margin:20px;color:#212529;}");
            sb.AppendLine(".hdr{background:#fff;padding:16px 20px;border-radius:8px;box-shadow:0 1px 4px rgba(0,0,0,.08);margin-bottom:14px;}");
            sb.AppendLine("input{padding:7px 12px;width:320px;border:1px solid #cbd5e1;border-radius:6px;margin-top:8px;}");
            sb.AppendLine("table{width:100%;border-collapse:collapse;background:#fff;border-radius:8px;overflow:hidden;box-shadow:0 1px 4px rgba(0,0,0,.08);font-size:13px;}");
            sb.AppendLine("th{background:#0f172a;color:#fff;padding:10px;text-align:left;cursor:pointer;user-select:none;}");
            sb.AppendLine("td{padding:8px 10px;border-bottom:1px solid #eef2f6;} tr:hover{background:#f8fafc;}");
            sb.AppendLine("a{color:inherit;text-decoration:none;font-weight:600;} a:hover{text-decoration:underline;}");
            sb.AppendLine("</style></head><body>");
            sb.AppendFormat("<div class='hdr'><h2 style='margin:0 0 6px 0'>📊 目录清单：{0}</h2>", WebUtility.HtmlEncode(rootDir));
            sb.AppendFormat("<div style='color:#64748b;font-size:13px'>生成时间：{0} &nbsp;|&nbsp; 文件：{1} 个（{2}） &nbsp;|&nbsp; 文件夹：{3} 个</div>",
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), fileCount, FormatUtil.FormatBytes(totalFileBytes), dirCount);
            sb.AppendLine("<input id='q' placeholder='输入文件名、扩展名或路径实时过滤...' oninput='flt()'></div>");
            sb.AppendLine("<table id='tbl'><thead><tr><th onclick='srt(0)'>名称 ⇅</th><th onclick='srt(1)'>类型 ⇅</th><th onclick='srt(2)'>大小 ⇅</th><th onclick='srt(3)'>修改时间 ⇅</th><th>完整路径</th></tr></thead><tbody>");

            foreach (var r in rows)
            {
                string color = GetTypeColorHex(r.Ext, r.IsDir);
                string hBg = heatmap ? GetHeatmapBg(r.SizeBytes, maxSz) : "";
                string uri = "file:///" + r.FullPath.Replace("\\", "/");
                sb.Append("<tr>");
                sb.AppendFormat("<td style='color:{0}'><a href='{1}' target='_blank'>{2}</a></td>",
                    color, WebUtility.HtmlEncode(uri), WebUtility.HtmlEncode((r.IsDir ? "📁 " : "") + r.Name));
                sb.AppendFormat("<td style='color:{0}'>{1}</td>", color, WebUtility.HtmlEncode(r.Type));
                sb.AppendFormat("<td data-sz='{0}' style='text-align:right;{1}'>{2}</td>", r.SizeBytes, hBg, WebUtility.HtmlEncode(FormatUtil.FormatBytes(r.SizeBytes)));
                sb.AppendFormat("<td>{0}</td>", r.Modified.ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendFormat("<td style='color:#64748b;font-size:12px'>{0}</td>", WebUtility.HtmlEncode(r.FullPath));
                sb.AppendLine("</tr>");
            }

            sb.AppendLine("</tbody></table><script>");
            sb.AppendLine("function flt(){var v=document.getElementById('q').value.toLowerCase();var trs=document.querySelectorAll('#tbl tbody tr');for(var i=0;i<trs.length;i++){trs[i].style.display=trs[i].innerText.toLowerCase().indexOf(v)>=0?'':'none';}}");
            sb.AppendLine("var asc=false;function srt(c){asc=!asc;var tb=document.querySelector('#tbl tbody');var arr=Array.prototype.slice.call(tb.rows);arr.sort(function(a,b){if(c===2){var x=Number(a.cells[2].getAttribute('data-sz')),y=Number(b.cells[2].getAttribute('data-sz'));return asc?x-y:y-x;}var s1=a.cells[c].innerText,s2=b.cells[c].innerText;return asc?s1.localeCompare(s2):s2.localeCompare(s1);});for(var i=0;i<arr.length;i++)tb.appendChild(arr[i]);}");
            sb.AppendLine("</script></body></html>");
            File.WriteAllText(outFile, sb.ToString(), new UTF8Encoding(false));
        }

        static void WriteCsvReport(string outFile, List<DirEntryRow> rows)
        {
            var sb = new StringBuilder();
            sb.AppendLine("名称,类型,大小(字节),可读大小,创建日期,修改日期,完整路径,所属目录");
            foreach (var r in rows)
            {
                sb.AppendFormat("{0},{1},{2},{3},{4},{5},{6},{7}\r\n",
                    CsvEsc(r.Name), CsvEsc(r.Type), r.SizeBytes, CsvEsc(FormatUtil.FormatBytes(r.SizeBytes)),
                    r.Created.ToString("yyyy-MM-dd HH:mm:ss"), r.Modified.ToString("yyyy-MM-dd HH:mm:ss"),
                    CsvEsc(r.FullPath), CsvEsc(r.ParentDir));
            }
            File.WriteAllText(outFile, sb.ToString(), new UTF8Encoding(true));
        }

        static void WriteMarkdownReport(string outFile, string rootDir, List<DirEntryRow> rows)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# 目录清单：" + rootDir);
            sb.AppendLine();
            sb.AppendLine("| 名称 | 类型 | 大小 | 修改时间 | 完整路径 |");
            sb.AppendLine("| :--- | :--- | ---: | :--- | :--- |");
            foreach (var r in rows)
            {
                sb.AppendFormat("| {0} | {1} | {2} | {3} | `{4}` |\r\n",
                    r.Name.Replace("|", "\\|"), r.Type, FormatUtil.FormatBytes(r.SizeBytes),
                    r.Modified.ToString("yyyy-MM-dd HH:mm"), r.FullPath);
            }
            File.WriteAllText(outFile, sb.ToString(), new UTF8Encoding(false));
        }

        static string CsvEsc(string s) { return "\"" + (s ?? "").Replace("\"", "\"\"") + "\""; }
    }
}
