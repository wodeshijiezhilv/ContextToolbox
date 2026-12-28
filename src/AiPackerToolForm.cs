// AiPackerToolForm.cs
// 项目 AI 打包器（纯 C# 原生零依赖移植自 project_ai_packer.py）：
//   - 屏蔽游戏引擎缓存/开发产物目录 (.git, node_modules, Library, Temp, DerivedDataCache, bin, obj 等)
//   - 过滤敏感凭证 (.env, *.pem, *.key, *secret*) 与锁文件/压缩文件
//   - 解析 .gitignore 通配规则、转换 .docx/.xlsx 为 Markdown
//   - 生成完整目录树（带 [Pack n] 分包定位）及受控数量/体积上限的 UTF-8 文本包 + manifest.json
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using System.Xml;

namespace ContextToolbox
{
    internal class AiPackerToolForm : Form
    {
        static readonly HashSet<string> IgnoredDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git",".hg",".svn",".idea",".vscode","__pycache__",".pytest_cache",".mypy_cache",".ruff_cache",
            "node_modules","venv",".venv","env",".env","dist","build",".tox",
            "Library","Temp","Obj","Builds","UserSettings","MemoryCaptures",
            "DerivedDataCache","Intermediate","Saved","Binaries",".godot",".import","local",
            "target","cmake-build-debug","cmake-build-release",".next",".nuxt",".turbo",".output",".parcel-cache",
            "coverage",".svelte-kit",".gradle",".cargo",".vs"
        };

        static readonly HashSet<string> IgnoredFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".DS_Store", "Thumbs.db", "desktop.ini" };

        static readonly HashSet<string> LockFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "package-lock.json", "yarn.lock", "pnpm-lock.yaml", "poetry.lock", "Cargo.lock", "composer.lock", "Gemfile.lock" };

        static readonly string[] SensitivePatterns =
        {
            ".env", ".env.*", ".npmrc", ".pypirc", "id_rsa*", "id_ed25519*", "id_ecdsa*",
            "credentials*.json", "secrets*.json", "*secret*", "*credential*", "*_token*",
            "*.pem", "*.key", "*.pfx", "*.p12", "*.crt"
        };

        static readonly HashSet<string> BinaryExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".pyc",".pyo",".exe",".dll",".so",".dylib",".class",".jar",".zip",".7z",".rar",".tar",".gz",".iso",".bin",
            ".pdf",".doc",".xls",".ppt",".pptx",".png",".jpg",".jpeg",".gif",".bmp",".webp",".ico",".tiff",".tif",
            ".tga",".dds",".psd",".hdr",".exr",".mp3",".wav",".ogg",".flac",".aac",".m4a",".mp4",".mov",".avi",".mkv",
            ".webm",".fbx",".obj",".blend",".gltf",".glb",".stl",".unitypackage",".asset",".prefab",".pak",".uasset",
            ".db",".sqlite",".sqlite3",".woff",".woff2",".ttf",".otf",".onnx",".pt",".pth",".ckpt",".safetensors"
        };

        static readonly Dictionary<string, string> LangMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            {".py","python"},{".pyw","python"},{".js","javascript"},{".jsx","jsx"},{".ts","typescript"},{".tsx","tsx"},
            {".json","json"},{".jsonl","json"},{".html","html"},{".htm","html"},{".css","css"},{".scss","scss"},
            {".md","markdown"},{".yaml","yaml"},{".yml","yaml"},{".toml","toml"},{".ini","ini"},{".cfg","ini"},
            {".xml","xml"},{".sql","sql"},{".sh","bash"},{".bat","batch"},{".ps1","powershell"},{".java","java"},
            {".c","c"},{".h","c"},{".cpp","cpp"},{".hpp","cpp"},{".cs","csharp"},{".go","go"},{".rs","rust"},
            {".rb","ruby"},{".php","php"},{".vue","vue"},{".svelte","svelte"},{".lua","lua"},{".dart","dart"}
        };

        internal class SourceItem
        {
            public string FullPath, RelPath, Text, EncodingLabel, Sha256;
            public long Size;
            public bool Converted;
        }

        string _rootDir;
        TextBox _txtProject, _txtOutDir;
        NumericUpDown _numMaxPacks, _numMaxPackMb, _numMaxSingleMb;
        CheckBox _chkGitignore, _chkManifest, _chkOfficeDoc, _chkOpenAfter;
        Label _lblStats, _lblStatus;
        Button _btnPack;

        public AiPackerToolForm(string projectDir)
        {
            _rootDir = (!string.IsNullOrEmpty(projectDir) && Directory.Exists(projectDir)) ? Path.GetFullPath(projectDir) : "";
            InitializeUi();
            Shown += (s, e) => { if (!string.IsNullOrEmpty(_rootDir)) RefreshPreviewAsync(); };
        }

        void InitializeUi()
        {
            DoubleBuffered = true;
            UiTheme.ApplyFormBase(this);
            Text = "📦 项目代码 AI 打包器（一键切分为大模型可上传文本包）";
            Size = new Size(670, 440);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            var card = new Panel { Location = new Point(14, 14), Size = new Size(626, 326), BackColor = UiTheme.CardBg };
            card.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, card.ClientRectangle, UiTheme.CardBorder, 6);

            var lblH = new Label { Location = new Point(16, 12), Size = new Size(590, 22), Font = UiTheme.FontBold(10F), ForeColor = UiTheme.Purple, Text = "智能过滤缓存与密钥，带目录结构树及分包标记打包代码（适配 Claude / ChatGPT / Gemini）" };

            var l1 = new Label { Location = new Point(16, 46), Size = new Size(80, 22), Text = "项目目录:", ForeColor = UiTheme.TextSub };
            _txtProject = new TextBox { Location = new Point(100, 44), Size = new Size(418, 24), ReadOnly = true, Text = string.IsNullOrEmpty(_rootDir) ? "请选择代码项目根目录..." : _rootDir };
            var b1 = UiTheme.CreateButton("浏览...", 526, 43, 84, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            b1.Click += (s, e) => { string d = FolderPicker.PickFolder("选择要打包的项目目录"); if (!string.IsNullOrEmpty(d)) { _rootDir = Path.GetFullPath(d); _txtProject.Text = _rootDir; RefreshPreviewAsync(); } };

            string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (!Directory.Exists(downloads)) downloads = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var l2 = new Label { Location = new Point(16, 80), Size = new Size(80, 22), Text = "输出目录:", ForeColor = UiTheme.TextSub };
            _txtOutDir = new TextBox { Location = new Point(100, 78), Size = new Size(418, 24), Text = downloads };
            var b2 = UiTheme.CreateButton("浏览...", 526, 77, 84, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            b2.Click += (s, e) => { string d = FolderPicker.PickFolder("选择输出目录"); if (!string.IsNullOrEmpty(d)) _txtOutDir.Text = Path.GetFullPath(d); };

            var lP = new Label { Location = new Point(16, 118), Size = new Size(84, 22), Text = "最多分包数:", ForeColor = UiTheme.TextSub };
            _numMaxPacks = new NumericUpDown { Location = new Point(102, 115), Size = new Size(64, 24), Minimum = 1, Maximum = 30, Value = 5 };

            var lM = new Label { Location = new Point(184, 118), Size = new Size(92, 22), Text = "单包上限(MB):", ForeColor = UiTheme.TextSub };
            _numMaxPackMb = new NumericUpDown { Location = new Point(278, 115), Size = new Size(68, 24), Minimum = 1, Maximum = 100, DecimalPlaces = 1, Value = 10 };

            var lS = new Label { Location = new Point(366, 118), Size = new Size(106, 22), Text = "单文件阈值(MB):", ForeColor = UiTheme.TextSub };
            _numMaxSingleMb = new NumericUpDown { Location = new Point(474, 115), Size = new Size(68, 24), Minimum = 1, Maximum = 50, DecimalPlaces = 1, Value = 5 };

            _chkGitignore = new CheckBox { Location = new Point(18, 152), Size = new Size(210, 22), Checked = true, Text = "遵守 .gitignore 规则" };
            _chkOfficeDoc = new CheckBox { Location = new Point(236, 152), Size = new Size(216, 22), Checked = true, Text = "将 .docx / .xlsx 转为 Markdown" };
            _chkManifest  = new CheckBox { Location = new Point(18, 180), Size = new Size(210, 22), Checked = true, Text = "同时输出 _manifest.json" };
            _chkOpenAfter = new CheckBox { Location = new Point(236, 180), Size = new Size(216, 22), Checked = true, Text = "打包完成后打开输出目录" };

            _numMaxPacks.ValueChanged += (s, e) => RefreshPreviewAsync();
            _numMaxPackMb.ValueChanged += (s, e) => RefreshPreviewAsync();
            _numMaxSingleMb.ValueChanged += (s, e) => RefreshPreviewAsync();
            _chkGitignore.CheckedChanged += (s, e) => RefreshPreviewAsync();
            _chkOfficeDoc.CheckedChanged += (s, e) => RefreshPreviewAsync();

            _lblStats = new Label
            {
                Location = new Point(16, 214),
                Size = new Size(594, 96),
                BackColor = Color.FromArgb(248, 250, 252),
                BorderStyle = BorderStyle.FixedSingle,
                Padding = new Padding(10, 8, 10, 8),
                Font = UiTheme.FontRegular(8.8F),
                ForeColor = UiTheme.TextMain,
                Text = "选择代码项目文件夹后将自动预估有效源码文件数、预计分包数与 Token 量..."
            };

            card.Controls.AddRange(new Control[]
            {
                lblH, l1, _txtProject, b1, l2, _txtOutDir, b2,
                lP, _numMaxPacks, lM, _numMaxPackMb, lS, _numMaxSingleMb,
                _chkGitignore, _chkOfficeDoc, _chkManifest, _chkOpenAfter, _lblStats
            });

            _lblStatus = new Label { Location = new Point(16, 356), Size = new Size(430, 24), Font = UiTheme.FontRegular(8.8F), ForeColor = UiTheme.TextSub, Text = "就绪" };
            _btnPack = UiTheme.CreateButton("📦 开始 AI 打包", 476, 350, 164, 34, UiTheme.Purple, Color.White, true);
            _btnPack.Enabled = false;
            _btnPack.Click += OnPackClick;

            Controls.AddRange(new Control[] { card, _lblStatus, _btnPack });
        }

        void RefreshPreviewAsync()
        {
            string reason;
            if (!BatchToolSafety.IsSafeTargetDir(_rootDir, out reason))
            {
                _lblStats.Text = reason;
                _btnPack.Enabled = false;
                return;
            }
            long maxSingleBytes = (long)((double)_numMaxSingleMb.Value * 1024 * 1024);
            long maxPackBytes = (long)((double)_numMaxPackMb.Value * 1024 * 1024);
            int maxPacks = (int)_numMaxPacks.Value;
            bool gi = _chkGitignore.Checked;
            bool office = _chkOfficeDoc.Checked;

            _btnPack.Enabled = false;
            _lblStatus.Text = "正在扫描代码项目...";

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var items = new List<SourceItem>();
                    var skipped = new List<KeyValuePair<string, string>>();
                    var tree = new List<KeyValuePair<string, bool>>();
                    ScanProject(_rootDir, maxSingleBytes, gi, office, items, skipped, tree, false);
                    long raw = 0;
                    foreach (var it in items) raw += it.Size;
                    int estPacks = items.Count == 0 ? 1 : Math.Min(maxPacks, Math.Max(1, (int)Math.Ceiling((double)raw / Math.Max(65536L, maxPackBytes))));
                    long estTokens = (long)(raw / 3.5);

                    BeginInvoke((Action)(() =>
                    {
                        _lblStats.Text = string.Format(
                            "有效代码/文档：{0} 个    |    已过滤/跳过：{1} 项\r\n" +
                            "文本总大小：{2}    |    估算约 {3:N0} Tokens\r\n" +
                            "预计切分方案：约 {4} 个 TXT 文件（上限 {5} 包，单包 <= {6:0.#} MB）",
                            items.Count, skipped.Count, FormatUtil.FormatBytes(raw), estTokens, estPacks, maxPacks, _numMaxPackMb.Value);
                        _lblStatus.Text = "扫描完成";
                        _btnPack.Enabled = (items.Count > 0);
                    }));
                }
                catch (Exception ex)
                {
                    BeginInvoke((Action)(() => { _lblStatus.Text = "扫描异常：" + ex.Message; }));
                }
            });
        }

        void OnPackClick(object sender, EventArgs e)
        {
            string outDir = (_txtOutDir.Text ?? "").Trim();
            if (string.IsNullOrEmpty(outDir)) return;
            Directory.CreateDirectory(outDir);

            long maxSingleBytes = (long)((double)_numMaxSingleMb.Value * 1024 * 1024);
            long maxPackBytes = Math.Max(65536L, (long)((double)_numMaxPackMb.Value * 1024 * 1024));
            int maxPacks = (int)_numMaxPacks.Value;
            bool gi = _chkGitignore.Checked;
            bool office = _chkOfficeDoc.Checked;
            bool incMan = _chkManifest.Checked;
            bool openAfter = _chkOpenAfter.Checked;

            _btnPack.Enabled = false;
            _lblStatus.Text = "正在读取、渲染分包并计算 SHA-256...";

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var items = new List<SourceItem>();
                    var skipped = new List<KeyValuePair<string, string>>();
                    var tree = new List<KeyValuePair<string, bool>>();
                    ScanProject(_rootDir, maxSingleBytes, gi, office, items, skipped, tree, true);

                    var sections = new List<string>(items.Count);
                    foreach (var it in items) sections.Add(RenderSection(it));

                    Dictionary<string, int> packOf;
                    var packs = PartitionSections(items, sections, maxPacks, maxPackBytes, out packOf);
                    int total = packs.Count;
                    string treeStr = BuildTreeText(_rootDir, tree, skipped, packOf, total > 1);
                    string stem = Regex.Replace(Path.GetFileName(_rootDir.TrimEnd('\\')), @"[^\w.-]+", "_").Trim('_');
                    if (string.IsNullOrEmpty(stem)) stem = "project";

                    var written = new List<string>();
                    string generated = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    string commonHeader = string.Format(
                        "# AI Project Pack\n\n- Project: {0}\n- Generated: {1}\n- Included files: {2}\n- Packs: {3} (Target Max: {4})\n" +
                        "- Note: Paths use forward slashes and are relative to the project root.\n\n# Directory Structure\n\n```text\n{5}\n```\n",
                        Path.GetFileName(_rootDir.TrimEnd('\\')), generated, items.Count, total, maxPacks, treeStr);

                    for (int p = 0; p < total; p++)
                    {
                        string head = (p == 0 || total == 1)
                            ? commonHeader
                            : string.Format("# AI Project Pack (continued)\n\n- Project: {0}\n- Pack: {1}/{2}\n- Note: 完整目录树位于 {3}_pack01_of_{2:D2}.txt。\n",
                                Path.GetFileName(_rootDir.TrimEnd('\\')), p + 1, total, stem);
                        string content = head + "\n# File Contents\n" + string.Join("", packs[p].ToArray());
                        string target = Path.Combine(outDir, string.Format("{0}_pack{1:D2}_of_{2:D2}.txt", stem, p + 1, total));
                        File.WriteAllText(target, content, new UTF8Encoding(false));
                        written.Add(target);
                    }

                    if (incMan)
                    {
                        string manPath = Path.Combine(outDir, stem + "_manifest.json");
                        WriteManifestJson(manPath, _rootDir, generated, items, skipped, written);
                        written.Add(manPath);
                    }

                    if (openAfter)
                    {
                        try { Process.Start("explorer.exe", "\"" + outDir + "\""); } catch { }
                    }

                    BeginInvoke((Action)(() =>
                    {
                        _btnPack.Enabled = true;
                        _lblStatus.ForeColor = UiTheme.Success;
                        _lblStatus.Text = string.Format("✔ 已输出 {0} 个打包文件至 {1}", written.Count, Path.GetFileName(outDir));
                        ModernDialog.Show(this, "✔ AI 项目打包完成", "生成文件：\r\n" + string.Join("\r\n", written.ToArray()), ModernDialogType.Success, outDir);
                    }));
                }
                catch (Exception ex)
                {
                    BeginInvoke((Action)(() =>
                    {
                        _btnPack.Enabled = true;
                        _lblStatus.ForeColor = UiTheme.Danger;
                        _lblStatus.Text = "打包失败：" + ex.Message;
                        ModernDialog.Show(this, "打包失败", ex.Message, ModernDialogType.Error);
                    }));
                }
            });
        }

        static void ScanProject(
            string rootDir, long maxSingleBytes, bool useGitignore, bool convertOffice,
            List<SourceItem> outFiles, List<KeyValuePair<string, string>> skipped, List<KeyValuePair<string, bool>> tree, bool readContents)
        {
            var giPatterns = useGitignore ? LoadGitignore(rootDir) : new List<string>();
            Walk(rootDir, "", maxSingleBytes, giPatterns, convertOffice, outFiles, skipped, tree, readContents);
        }

        static void Walk(
            string currentDir, string relPrefix, long maxSingleBytes, List<string> giPatterns, bool convertOffice,
            List<SourceItem> outFiles, List<KeyValuePair<string, string>> skipped, List<KeyValuePair<string, bool>> tree, bool readContents)
        {
            var dirs = new List<string>(Directory.GetDirectories(currentDir));
            dirs.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (string d in dirs)
            {
                string name = Path.GetFileName(d);
                string rel = string.IsNullOrEmpty(relPrefix) ? name : (relPrefix + "/" + name);
                if (IgnoredDirs.Contains(name))
                {
                    tree.Add(new KeyValuePair<string, bool>(rel, true));
                    skipped.Add(new KeyValuePair<string, string>(rel + "/", "缓存或构建目录"));
                    continue;
                }
                if (giPatterns.Count > 0 && MatchGitignore(rel, true, giPatterns))
                {
                    tree.Add(new KeyValuePair<string, bool>(rel, true));
                    skipped.Add(new KeyValuePair<string, string>(rel + "/", ".gitignore 忽略"));
                    continue;
                }
                tree.Add(new KeyValuePair<string, bool>(rel, true));
                Walk(d, rel, maxSingleBytes, giPatterns, convertOffice, outFiles, skipped, tree, readContents);
            }

            var files = new List<string>(Directory.GetFiles(currentDir));
            files.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (string f in files)
            {
                string name = Path.GetFileName(f);
                string ext = Path.GetExtension(f).ToLowerInvariant();
                string rel = string.IsNullOrEmpty(relPrefix) ? name : (relPrefix + "/" + name);
                tree.Add(new KeyValuePair<string, bool>(rel, false));

                if (IgnoredFiles.Contains(name)) { skipped.Add(new KeyValuePair<string, string>(rel, "系统元文件")); continue; }
                if (Regex.IsMatch(name, @"^.+(_pack\d+_of_\d+\.txt|_manifest\.json)$", RegexOptions.IgnoreCase))
                { skipped.Add(new KeyValuePair<string, string>(rel, "历史打包产物")); continue; }
                if (IsSensitive(name)) { skipped.Add(new KeyValuePair<string, string>(rel, "敏感密钥/环境变量保护")); continue; }
                if (LockFiles.Contains(name)) { skipped.Add(new KeyValuePair<string, string>(rel, "依赖锁文件")); continue; }
                if (name.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".min.css", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".map", StringComparison.OrdinalIgnoreCase))
                { skipped.Add(new KeyValuePair<string, string>(rel, "压缩或映射文件")); continue; }
                if (giPatterns.Count > 0 && MatchGitignore(rel, false, giPatterns))
                { skipped.Add(new KeyValuePair<string, string>(rel, ".gitignore 忽略")); continue; }

                long len = 0;
                try { len = new FileInfo(f).Length; } catch { continue; }
                if (len > maxSingleBytes)
                { skipped.Add(new KeyValuePair<string, string>(rel, "超过单文件体积上限 " + FormatUtil.FormatBytes(maxSingleBytes))); continue; }

                if (convertOffice && (ext == ".docx" || ext == ".xlsx"))
                {
                    string md = readContents ? TryConvertOffice(f, ext) : "[Office]";
                    outFiles.Add(new SourceItem
                    {
                        FullPath = f, RelPath = rel, Size = readContents ? Encoding.UTF8.GetByteCount(md) : len,
                        Text = md, EncodingLabel = ext + " -> Markdown", Converted = true,
                        Sha256 = readContents ? ComputeSha(f) : ""
                    });
                    continue;
                }

                if (BinaryExts.Contains(ext))
                { skipped.Add(new KeyValuePair<string, string>(rel, "二进制或媒体资源")); continue; }

                if (readContents)
                {
                    byte[] raw = File.ReadAllBytes(f);
                    if (LooksBinary(raw)) { skipped.Add(new KeyValuePair<string, string>(rel, "二进制内容")); continue; }
                    string text = DecodeUtf8OrGbk(raw);
                    outFiles.Add(new SourceItem
                    {
                        FullPath = f, RelPath = rel, Size = raw.Length, Text = text, EncodingLabel = "utf-8",
                        Sha256 = ComputeShaBytes(raw)
                    });
                }
                else
                {
                    outFiles.Add(new SourceItem { FullPath = f, RelPath = rel, Size = len });
                }
            }
        }

        static bool LooksBinary(byte[] buf)
        {
            int check = Math.Min(buf.Length, 4096);
            for (int i = 0; i < check; i++) if (buf[i] == 0) return true;
            return false;
        }

        static string DecodeUtf8OrGbk(byte[] buf)
        {
            try
            {
                var strictUtf8 = new UTF8Encoding(false, true);
                return strictUtf8.GetString(buf).TrimStart('\uFEFF');
            }
            catch
            {
                try { return Encoding.GetEncoding(936).GetString(buf); }
                catch { return Encoding.UTF8.GetString(buf); }
            }
        }

        static string TryConvertOffice(string path, string ext)
        {
            try
            {
                using (var zip = ZipFile.OpenRead(path))
                {
                    if (ext == ".docx")
                    {
                        var entry = zip.GetEntry("word/document.xml");
                        if (entry == null) return "";
                        using (var s = entry.Open())
                        {
                            var doc = new XmlDocument();
                            doc.Load(s);
                            var sb = new StringBuilder();
                            var nodes = doc.GetElementsByTagName("p", "http://schemas.openxmlformats.org/wordprocessingml/2006/main");
                            foreach (XmlNode p in nodes) sb.AppendLine(p.InnerText);
                            return sb.ToString();
                        }
                    }
                    else
                    {
                        var shared = new List<string>();
                        var ss = zip.GetEntry("xl/sharedStrings.xml");
                        if (ss != null)
                        {
                            using (var s = ss.Open())
                            {
                                var doc = new XmlDocument();
                                doc.Load(s);
                                foreach (XmlNode si in doc.GetElementsByTagName("si", "http://schemas.openxmlformats.org/spreadsheetml/2006/main"))
                                    shared.Add(si.InnerText);
                            }
                        }
                        var sb = new StringBuilder();
                        foreach (var e in zip.Entries)
                        {
                            if (!e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase)) continue;
                            sb.AppendLine("## Sheet: " + Path.GetFileNameWithoutExtension(e.Name));
                            using (var s = e.Open())
                            {
                                var doc = new XmlDocument();
                                doc.Load(s);
                                foreach (XmlNode row in doc.GetElementsByTagName("row", "http://schemas.openxmlformats.org/spreadsheetml/2006/main"))
                                {
                                    var cells = new List<string>();
                                    foreach (XmlNode c in row.ChildNodes)
                                    {
                                        string t = (c.Attributes != null && c.Attributes["t"] != null) ? c.Attributes["t"].Value : "";
                                        string val = c.InnerText;
                                        int idx;
                                        if (t == "s" && int.TryParse(val, out idx) && idx >= 0 && idx < shared.Count) val = shared[idx];
                                        cells.Add(val.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " "));
                                    }
                                    if (cells.Count > 0) sb.AppendLine("| " + string.Join(" | ", cells.ToArray()) + " |");
                                }
                            }
                            sb.AppendLine();
                        }
                        return sb.ToString();
                    }
                }
            }
            catch (Exception ex) { return "[文档解析失败: " + ex.Message + "]"; }
        }

        static bool IsSensitive(string name)
        {
            foreach (string pat in SensitivePatterns)
            {
                string rx = "^" + Regex.Escape(pat).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
                if (Regex.IsMatch(name, rx, RegexOptions.IgnoreCase)) return true;
            }
            return false;
        }

        static List<string> LoadGitignore(string rootDir)
        {
            var res = new List<string>();
            string p = Path.Combine(rootDir, ".gitignore");
            if (!File.Exists(p)) return res;
            foreach (string line in File.ReadAllLines(p, Encoding.UTF8))
            {
                string t = (line ?? "").Trim();
                if (!string.IsNullOrEmpty(t) && !t.StartsWith("#") && !t.StartsWith("!")) res.Add(t);
            }
            return res;
        }

        static bool MatchGitignore(string rel, bool isDir, List<string> patterns)
        {
            string norm = rel.Trim('/');
            string name = norm.Contains("/") ? norm.Substring(norm.LastIndexOf('/') + 1) : norm;
            foreach (string pat in patterns)
            {
                bool dirOnly = pat.EndsWith("/");
                if (dirOnly && !isDir) continue;
                string cp = pat.TrimEnd('/').TrimStart('/');
                string rx = "^" + Regex.Escape(cp).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
                if (cp.Contains("/"))
                {
                    if (Regex.IsMatch(norm, rx, RegexOptions.IgnoreCase)) return true;
                }
                else
                {
                    if (Regex.IsMatch(name, rx, RegexOptions.IgnoreCase)) return true;
                }
            }
            return false;
        }

        static string RenderSection(SourceItem it)
        {
            string body = it.Text ?? "";
            if (body.Length > 0 && !body.EndsWith("\n")) body += "\n";
            string ext = Path.GetExtension(it.FullPath).ToLowerInvariant();
            string lang;
            if (it.Converted) lang = "markdown";
            else if (!LangMap.TryGetValue(ext, out lang)) lang = "text";

            int maxTicks = 3;
            foreach (Match m in Regex.Matches(body, "`+")) if (m.Length >= maxTicks) maxTicks = m.Length + 1;
            string fence = new string('`', maxTicks);
            return string.Format("\n## FILE: {0} ({1})\n{2}{3}\n{4}{2}\n## END FILE: {0}\n",
                it.RelPath, FormatUtil.FormatBytes(it.Size), fence, lang, body);
        }

        static List<List<string>> PartitionSections(
            List<SourceItem> files, List<string> sections, int maxPacks, long maxPackBytes, out Dictionary<string, int> packOf)
        {
            packOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var packs = new List<List<string>>();
            if (sections.Count == 0) { packs.Add(new List<string>()); return packs; }

            var secBytes = new long[sections.Count];
            long total = 0;
            for (int i = 0; i < sections.Count; i++) { secBytes[i] = Encoding.UTF8.GetByteCount(sections[i]); total += secBytes[i]; }

            int targetPacks = Math.Min(maxPacks, Math.Max(1, (int)Math.Ceiling((double)total / maxPackBytes)));
            long perPackCap = (total / maxPackBytes < maxPacks) ? maxPackBytes : Math.Max(maxPackBytes, (long)Math.Ceiling((double)total / targetPacks));
            if (targetPacks <= 1 || sections.Count == 1)
            {
                foreach (var f in files) packOf[f.RelPath] = 1;
                packs.Add(sections);
                return packs;
            }

            long avg = (long)Math.Ceiling((double)total / targetPacks);
            var cur = new List<string>();
            long curBytes = 0;
            for (int i = 0; i < sections.Count; i++)
            {
                int rem = sections.Count - i;
                int need = targetPacks - packs.Count;
                if (cur.Count > 0 && packs.Count + 1 < targetPacks && (curBytes + secBytes[i] > perPackCap || (curBytes >= avg && rem >= need)))
                {
                    packs.Add(cur);
                    cur = new List<string>();
                    curBytes = 0;
                }
                cur.Add(sections[i]);
                curBytes += secBytes[i];
                packOf[files[i].RelPath] = packs.Count + 1;
            }
            if (cur.Count > 0) packs.Add(cur);
            return packs;
        }

        static string BuildTreeText(string rootDir, List<KeyValuePair<string, bool>> tree, List<KeyValuePair<string, string>> skipped, Dictionary<string, int> packOf, bool annotatePacks)
        {
            var skipMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in skipped) if (!skipMap.ContainsKey(kv.Key)) skipMap[kv.Key] = kv.Value;

            var sb = new StringBuilder();
            sb.AppendLine(Path.GetFileName(rootDir.TrimEnd('\\')) + "/");
            foreach (var kv in tree)
            {
                string rel = kv.Key;
                bool isDir = kv.Value;
                var parts = rel.Split('/');
                string indent = new string(' ', parts.Length * 4);
                string name = parts[parts.Length - 1];
                if (isDir)
                {
                    string rsn;
                    sb.AppendLine(skipMap.TryGetValue(rel + "/", out rsn) ? string.Format("{0}{1}/  [未展开：{2}]", indent, name, rsn) : string.Format("{0}{1}/", indent, name));
                }
                else
                {
                    string rsn;
                    int p;
                    if (skipMap.TryGetValue(rel, out rsn))
                        sb.AppendLine(string.Format("{0}{1}  [未嵌入正文：{2}]", indent, name, rsn));
                    else if (annotatePacks && packOf.TryGetValue(rel, out p))
                        sb.AppendLine(string.Format("{0}{1}  [Pack {2}]", indent, name, p));
                    else
                        sb.AppendLine(indent + name);
                }
            }
            return sb.ToString().TrimEnd();
        }

        static void WriteManifestJson(string manPath, string rootDir, string generated, List<SourceItem> items, List<KeyValuePair<string, string>> skipped, List<string> packs)
        {
            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendFormat("  \"project\": {0},\n", JsonStr(Path.GetFileName(rootDir.TrimEnd('\\'))));
            sb.AppendFormat("  \"project_root\": {0},\n", JsonStr(rootDir));
            sb.AppendFormat("  \"generated\": {0},\n", JsonStr(generated));
            sb.AppendLine("  \"included\": [");
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                sb.AppendFormat("    {{\"path\":{0},\"size\":{1},\"sha256\":{2}}}{3}\n",
                    JsonStr(it.RelPath), it.Size, JsonStr(it.Sha256), i + 1 < items.Count ? "," : "");
            }
            sb.AppendLine("  ],");
            sb.AppendLine("  \"packs\": [");
            for (int i = 0; i < packs.Count; i++)
                sb.AppendFormat("    {0}{1}\n", JsonStr(Path.GetFileName(packs[i])), i + 1 < packs.Count ? "," : "");
            sb.AppendLine("  ]");
            sb.AppendLine("}");
            File.WriteAllText(manPath, sb.ToString(), new UTF8Encoding(false));
        }

        static string JsonStr(string s)
        {
            return "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n") + "\"";
        }

        static string ComputeSha(string f) { using (var fs = File.OpenRead(f)) using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant(); }
        static string ComputeShaBytes(byte[] b) { using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(b)).Replace("-", "").ToLowerInvariant(); }
    }
}
