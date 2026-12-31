// UiControls.cs
// 共享 Fluent UI 控件、平滑进度条、任务栏进度条、现代弹窗、目录选择与 HKCU 右键菜单动态注册器
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ContextToolbox
{
    internal static class UiTheme
    {
        public static readonly Color Bg          = Color.FromArgb(246, 248, 250);
        public static readonly Color CardBg      = Color.White;
        public static readonly Color CardBorder  = Color.FromArgb(222, 226, 230);
        public static readonly Color Primary     = Color.FromArgb(0, 102, 204);
        public static readonly Color PrimarySoft = Color.FromArgb(232, 240, 254);
        public static readonly Color Teal        = Color.FromArgb(13, 148, 136);
        public static readonly Color TealSoft    = Color.FromArgb(230, 247, 245);
        public static readonly Color Purple      = Color.FromArgb(111, 66, 193);
        public static readonly Color PurpleSoft  = Color.FromArgb(243, 236, 255);
        public static readonly Color Success     = Color.FromArgb(16, 124, 65);
        public static readonly Color SuccessSoft = Color.FromArgb(230, 244, 234);
        public static readonly Color Danger      = Color.FromArgb(209, 52, 56);
        public static readonly Color DangerSoft  = Color.FromArgb(253, 237, 237);
        public static readonly Color Warning     = Color.FromArgb(196, 106, 0);
        public static readonly Color WarningSoft = Color.FromArgb(255, 244, 229);
        public static readonly Color TextMain    = Color.FromArgb(33, 37, 41);
        public static readonly Color TextSub     = Color.FromArgb(108, 117, 125);
        public static readonly Color BtnNeutral  = Color.FromArgb(234, 238, 243);
        public static readonly Color LogBg       = Color.FromArgb(30, 30, 30);
        public static readonly Color LogText     = Color.FromArgb(220, 220, 220);

        static readonly Dictionary<string, Font> _fontCache = new Dictionary<string, Font>(StringComparer.Ordinal);
        static Icon _cachedAppIcon;
        static bool _iconTried;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

        public static Font FontRegular(float size) { return GetCachedFont(size, FontStyle.Regular); }
        public static Font FontBold(float size) { return GetCachedFont(size, FontStyle.Bold); }

        static Font GetCachedFont(float size, FontStyle style)
        {
            string key = size.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "_" + (int)style;
            lock (_fontCache)
            {
                Font f;
                if (!_fontCache.TryGetValue(key, out f))
                {
                    f = new Font("Microsoft YaHei UI", size, style, GraphicsUnit.Point);
                    _fontCache[key] = f;
                }
                return f;
            }
        }

        public static Icon GetAppIcon()
        {
            if (!_iconTried)
            {
                _iconTried = true;
                try { _cachedAppIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
                catch { _cachedAppIcon = null; }
            }
            return _cachedAppIcon;
        }

        public static void SetPlaceholder(TextBox tb, string text)
        {
            if (tb == null || string.IsNullOrEmpty(text)) return;
            Action apply = () => { try { SendMessage(tb.Handle, 0x1501, (IntPtr)1, text); } catch { } };
            if (tb.IsHandleCreated) apply();
            else tb.HandleCreated += (s, e) => apply();
        }

        public static float GetDpiScale(Control c)
        {
            try
            {
                using (var g = c != null ? c.CreateGraphics() : Graphics.FromHwnd(IntPtr.Zero))
                {
                    float s = g.DpiX / 96.0F;
                    return (s > 1.01F && s <= 4.0F) ? s : 1.0F;
                }
            }
            catch { return 1.0F; }
        }

        public static int ScalePx(Control c, int px)
        {
            return (int)Math.Round(px * GetDpiScale(c));
        }

        static void ScaleListViewColumns(Control root, float scale)
        {
            foreach (Control child in root.Controls)
            {
                var lv = child as ListView;
                if (lv != null)
                {
                    foreach (ColumnHeader col in lv.Columns)
                        col.Width = Math.Max(24, (int)Math.Round(col.Width * scale));
                }
                if (child.HasChildren) ScaleListViewColumns(child, scale);
            }
        }

        public static void ApplyCleanDpiAndClamp(Form f)
        {
            if (f == null || f.IsDisposed) return;
            float scale = GetDpiScale(f);
            Rectangle wa = Screen.FromControl(f).WorkingArea;

            if (scale > 1.01F)
            {
                Size origMin = f.MinimumSize;
                f.MinimumSize = Size.Empty;
                f.SuspendLayout();
                try
                {
                    f.Scale(new SizeF(scale, scale));
                    ScaleListViewColumns(f, scale);
                }
                finally
                {
                    f.ResumeLayout(true);
                }
                if (origMin != Size.Empty)
                {
                    f.MinimumSize = new Size(
                        Math.Min((int)Math.Round(origMin.Width * scale), Math.Max(320, wa.Width - 20)),
                        Math.Min((int)Math.Round(origMin.Height * scale), Math.Max(240, wa.Height - 20)));
                }
            }

            // 防止高缩放/小分辨率笔记本屏幕下窗口溢出屏幕或被任务栏遮挡
            int maxW = Math.Max(360, wa.Width - 16);
            int maxH = Math.Max(280, wa.Height - 16);
            bool clamped = false;
            int newW = f.Width;
            int newH = f.Height;
            if (newW > maxW) { newW = maxW; clamped = true; }
            if (newH > maxH) { newH = maxH; clamped = true; }

            if (clamped)
            {
                if (f.MinimumSize.Width > newW || f.MinimumSize.Height > newH)
                    f.MinimumSize = new Size(Math.Min(f.MinimumSize.Width, newW), Math.Min(f.MinimumSize.Height, newH));
                if (f.FormBorderStyle == FormBorderStyle.FixedDialog || f.FormBorderStyle == FormBorderStyle.FixedSingle)
                    f.AutoScroll = true;
                f.Size = new Size(newW, newH);
            }

            // 确保窗口完全位于当前屏幕工作区内
            if (f.StartPosition == FormStartPosition.CenterScreen || f.StartPosition == FormStartPosition.CenterParent || clamped)
            {
                int left = wa.Left + Math.Max(0, (wa.Width - f.Width) / 2);
                int top = wa.Top + Math.Max(0, (wa.Height - f.Height) / 2);
                f.Location = new Point(left, top);
            }
        }

        public static void ApplyFormBase(Form f)
        {
            // 禁止在控件尚未添加完之前做半吊子 DPI 缩放；统一在 Load 时整体等比缩放并钳制到屏幕工作区
            f.AutoScaleMode = AutoScaleMode.None;
            f.Font = FontRegular(9F);
            f.BackColor = Bg;
            f.ForeColor = TextMain;
            try
            {
                var appIcon = GetAppIcon();
                if (appIcon != null) f.Icon = appIcon;
            }
            catch { }
            bool dpiApplied = false;
            f.Load += (s, e) =>
            {
                if (dpiApplied) return;
                dpiApplied = true;
                ApplyCleanDpiAndClamp(f);
            };
        }

        public static Button CreateButton(string text, int x, int y, int w, int h, Color bg, Color fg, bool bold)
        {
            var btn = new Button
            {
                Location = new Point(x, y),
                Size = new Size(w, h),
                FlatStyle = FlatStyle.Flat,
                BackColor = bg,
                ForeColor = fg,
                Font = bold ? FontBold(9F) : FontRegular(9F),
                Text = text,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = (bg == BtnNeutral || bg == CardBg) ? 1 : 0;
            btn.FlatAppearance.BorderColor = Color.FromArgb(204, 210, 218);
            return btn;
        }

        public static void DrawRoundedBorder(Graphics g, Rectangle rect, Color borderColor, int radius)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(borderColor, 1F))
            {
                var r = new Rectangle(rect.X, rect.Y, rect.Width - 1, rect.Height - 1);
                using (var path = GetRoundedPath(r, radius)) g.DrawPath(pen, path);
            }
        }

        public static GraphicsPath GetRoundedPath(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int d = radius * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static bool CopyTextSafe(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch
            {
                try
                {
                    var psi = new ProcessStartInfo("clip")
                    {
                        UseShellExecute = false,
                        RedirectStandardInput = true,
                        CreateNoWindow = true
                    };
                    using (var p = Process.Start(psi))
                    {
                        byte[] bytes = Encoding.Unicode.GetBytes(text);
                        p.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                        p.StandardInput.Close();
                        p.WaitForExit(3000);
                        return p.ExitCode == 0;
                    }
                }
                catch { return false; }
            }
        }

        public static void OpenUrlSafe(string url)
        {
            if (string.IsNullOrEmpty(url)) return;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }
    }

    internal class DoubleBufferedListView : ListView
    {
        public DoubleBufferedListView() { DoubleBuffered = true; }
    }

    internal class SmoothProgressBar : Control
    {
        int _value;
        int _maximum = 1000;
        bool _isMarquee;
        int _marqueePos;
        Color _colorLeft = Color.FromArgb(51, 153, 255);
        Color _colorRight = Color.FromArgb(0, 102, 204);
        readonly System.Windows.Forms.Timer _mqTimer = new System.Windows.Forms.Timer { Interval = 30 };

        public SmoothProgressBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            _mqTimer.Tick += (s, e) => { _marqueePos = (_marqueePos + 10) % (Width + 120); Invalidate(); };
        }

        public int Maximum { get { return _maximum; } set { _maximum = Math.Max(1, value); Invalidate(); } }
        public int Value { get { return _value; } set { _value = Math.Max(0, Math.Min(_maximum, value)); Invalidate(); } }

        public bool IsMarquee
        {
            get { return _isMarquee; }
            set
            {
                if (_isMarquee == value) return;
                _isMarquee = value;
                if (_isMarquee) _mqTimer.Start(); else _mqTimer.Stop();
                Invalidate();
            }
        }

        public void SetColors(Color left, Color right)
        {
            if (_colorLeft == left && _colorRight == right) return;
            _colorLeft = left;
            _colorRight = right;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var bgRect = new Rectangle(0, 0, Width - 1, Height - 1);
            if (bgRect.Width <= 4 || bgRect.Height <= 4) return;

            using (var bgBrush = new SolidBrush(Color.FromArgb(233, 236, 239)))
            using (var path = UiTheme.GetRoundedPath(bgRect, 4))
                g.FillPath(bgBrush, path);

            if (_isMarquee)
            {
                int mw = 120;
                var mqRect = new Rectangle(_marqueePos - mw, 0, mw, Height);
                using (var clipPath = UiTheme.GetRoundedPath(bgRect, 4))
                {
                    g.SetClip(clipPath);
                    using (var brush = new LinearGradientBrush(new Point(mqRect.Left, 0), new Point(mqRect.Right, 0),
                        Color.FromArgb(90, _colorLeft), _colorRight))
                        g.FillRectangle(brush, mqRect);
                    g.ResetClip();
                }
            }
            else if (_value > 0)
            {
                int fillW = (int)((double)_value / _maximum * Width);
                if (fillW > 2)
                {
                    var fillRect = new Rectangle(0, 0, Math.Min(Width - 1, fillW), Height - 1);
                    using (var brush = new LinearGradientBrush(new Point(0, 0), new Point(Math.Max(4, fillW), 0), _colorLeft, _colorRight))
                    using (var path = UiTheme.GetRoundedPath(fillRect, 4))
                        g.FillPath(brush, path);
                }
            }

            using (var pen = new Pen(Color.FromArgb(218, 222, 228), 1F))
            using (var path = UiTheme.GetRoundedPath(bgRect, 4))
                g.DrawPath(pen, path);
        }

        protected override void Dispose(bool disposing)
        {
            _mqTimer.Dispose();
            base.Dispose(disposing);
        }
    }

    internal enum TaskbarState { NoProgress = 0, Indeterminate = 1, Normal = 2, Error = 4, Paused = 8 }

    internal static class TaskbarProgress
    {
        [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ITaskbarList3
        {
            [PreserveSig] void HrInit();
            [PreserveSig] void AddTab(IntPtr hwnd);
            [PreserveSig] void DeleteTab(IntPtr hwnd);
            [PreserveSig] void ActivateTab(IntPtr hwnd);
            [PreserveSig] void SetActiveAlt(IntPtr hwnd);
            [PreserveSig] void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fFullscreen);
            [PreserveSig] void SetProgressValue(IntPtr hwnd, ulong ullCompleted, ulong ullTotal);
            [PreserveSig] void SetProgressState(IntPtr hwnd, int tbpFlags);
        }

        [ComImport, Guid("56fdf344-fd6d-11d0-958a-006097c9a090"), ClassInterface(ClassInterfaceType.None)]
        class TaskbarInstance { }

        static ITaskbarList3 _instance;
        static bool _initTried;

        static ITaskbarList3 Get()
        {
            if (!_initTried)
            {
                _initTried = true;
                try { _instance = (ITaskbarList3)new TaskbarInstance(); _instance.HrInit(); }
                catch { _instance = null; }
            }
            return _instance;
        }

        public static void SetState(IntPtr hwnd, TaskbarState state)
        {
            try { var t = Get(); if (t != null && hwnd != IntPtr.Zero) t.SetProgressState(hwnd, (int)state); } catch { }
        }

        public static void SetValue(IntPtr hwnd, ulong done, ulong total)
        {
            try { var t = Get(); if (t != null && hwnd != IntPtr.Zero && total > 0) t.SetProgressValue(hwnd, done, total); } catch { }
        }
    }

    internal enum ModernDialogType { Info, Success, Warning, Error }

    internal class ModernDialog : Form
    {
        public static void Show(IWin32Window owner, string title, string content, ModernDialogType type,
            string copyText = null, string openUrl = null)
        {
            using (var dlg = new ModernDialog(title, content, type, copyText, openUrl))
            {
                if (owner != null) dlg.ShowDialog(owner);
                else dlg.ShowDialog();
            }
        }

        private ModernDialog(string title, string content, ModernDialogType type, string copyText, string openUrl)
        {
            Text = "右键菜单工具箱 — " + title;
            UiTheme.ApplyFormBase(this);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(510, 276);

            Color accentColor;
            string iconStr;
            switch (type)
            {
                case ModernDialogType.Success: accentColor = UiTheme.Success; iconStr = "✔"; break;
                case ModernDialogType.Warning: accentColor = UiTheme.Warning; iconStr = "⚠"; break;
                case ModernDialogType.Error:   accentColor = UiTheme.Danger;  iconStr = "❌"; break;
                default:                       accentColor = UiTheme.Primary; iconStr = "ℹ"; break;
            }

            var pnlTop = new Panel { Location = new Point(0, 0), Size = new Size(510, 54), BackColor = Color.White };
            pnlTop.Paint += (s, e) => { using (var pen = new Pen(Color.FromArgb(228, 232, 236))) e.Graphics.DrawLine(pen, 0, 53, 510, 53); };

            var lblIcon = new Label
            {
                Location = new Point(16, 11),
                Size = new Size(32, 32),
                Font = new Font("Segoe UI Symbol", 15F, FontStyle.Bold),
                ForeColor = accentColor,
                Text = iconStr,
                TextAlign = ContentAlignment.MiddleCenter
            };
            var lblTitle = new Label
            {
                Location = new Point(54, 15),
                Size = new Size(436, 24),
                Font = UiTheme.FontBold(10.5F),
                ForeColor = UiTheme.TextMain,
                Text = title
            };
            pnlTop.Controls.AddRange(new Control[] { lblIcon, lblTitle });

            var txtBox = new TextBox
            {
                Location = new Point(18, 68),
                Size = new Size(474, 140),
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Consolas", 9F),
                Text = content ?? ""
            };

            var btnOk = UiTheme.CreateButton("确定", 396, 224, 96, 34, accentColor, Color.White, true);
            btnOk.DialogResult = DialogResult.OK;
            Controls.AddRange(new Control[] { pnlTop, txtBox, btnOk });

            int nextX = 288;
            if (!string.IsNullOrEmpty(copyText))
            {
                var btnCopy = UiTheme.CreateButton("📋 复制内容", nextX, 224, 100, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
                btnCopy.Click += (s, e) => { if (UiTheme.CopyTextSafe(copyText)) btnCopy.Text = "✔ 已复制"; };
                Controls.Add(btnCopy);
                nextX -= 114;
            }
            if (!string.IsNullOrEmpty(openUrl))
            {
                var btnOpen = UiTheme.CreateButton("🌐 浏览器打开", nextX - 6, 224, 112, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
                btnOpen.Click += (s, e) => UiTheme.OpenUrlSafe(openUrl);
                Controls.Add(btnOpen);
            }
            AcceptButton = btnOk;
        }
    }

    internal static class FolderPicker
    {
        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        class FileOpenDialogRCW { }

        [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr hwndOwner);
            void SetFileTypes();
            void SetFileTypeIndex();
            void GetFileTypeIndex();
            void Advise();
            void Unadvise();
            void SetOptions(uint fos);
            void GetOptions(out uint pfos);
            void SetDefaultFolder();
            void SetFolder();
            void GetFolder();
            void GetCurrentSelection();
            void SetFileName();
            void GetFileName();
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
            void SetOkButtonLabel();
            void SetFileNameLabel();
            void GetResult(out IShellItem ppsi);
        }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler();
            void GetParent();
            void GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
        }

        public static string PickFolder(string title)
        {
            try
            {
                var dlg = (IFileDialog)new FileOpenDialogRCW();
                try
                {
                    uint opts;
                    dlg.GetOptions(out opts);
                    dlg.SetOptions(opts | 0x00000020u | 0x00000040u | 0x00000800u); // FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST
                    if (!string.IsNullOrEmpty(title)) dlg.SetTitle(title);
                    int hr = dlg.Show(IntPtr.Zero);
                    if (hr == 0)
                    {
                        IShellItem item;
                        dlg.GetResult(out item);
                        if (item != null)
                        {
                            try
                            {
                                string path;
                                item.GetDisplayName(0x80058000u, out path); // SIGDN_FILESYSPATH
                                return path;
                            }
                            finally { Marshal.ReleaseComObject(item); }
                        }
                        return null;
                    }
                    if (hr == unchecked((int)0x800704C7)) return null; // 用户取消
                }
                finally { Marshal.ReleaseComObject(dlg); }
            }
            catch { }

            string result = null;
            using (var fb = new FolderBrowserDialog { Description = title, ShowNewFolderButton = true })
            {
                if (fb.ShowDialog() == DialogResult.OK) result = fb.SelectedPath;
            }
            return result;
        }
    }

    // ---------------------------------------------------------------- HKCU 统一右键菜单动态注册器
    internal static class RegistryMenuManager
    {
        const string MenuName = "ContextToolbox";

        public static void ApplyMenus(ToolboxSettings settings, string exePath)
        {
            if (settings == null) settings = ToolboxSettings.Load();
            settings.Normalize();
            if (string.IsNullOrEmpty(exePath)) exePath = Application.ExecutablePath;
            RemoveAllMenus();

            // 1. 文件与文件夹二级分层级联菜单（高频操作直达第一层，低频项按功能收纳至子菜单，避免单层过长）
            foreach (string cls in new[] { "*", "Directory" })
            {
                bool isFile = (cls == "*");
                string root = string.Format(@"Software\Classes\{0}\shell\{1}", cls, MenuName);
                SetSz(root, "MUIVerb", "右键菜单工具箱");
                SetSz(root, "Icon", exePath);
                SetSz(root, "SubCommands", "");

                bool needSep = false;
                if (settings.EnableFastCopy)
                {
                    AddSub(root, "01_copy", "⚡ 极速复制到…", string.Format("\"{0}\" --local-copy \"%1\"", exePath), exePath, false);
                    AddSub(root, "02_move", "⚡ 极速移动到…", string.Format("\"{0}\" --local-move \"%1\"", exePath), exePath, false);
                    needSep = true;
                }
                if (isFile)
                {
                    if (settings.EnableAltare)
                    {
                        string sendGrp = AddSubGroup(root, "03_sharegrp", "📦 发送与云端分享", exePath, needSep);
                        AddSub(sendGrp, "01_devsend", "📦 发送到我的设备（自动直传 / 切片）", string.Format("\"{0}\" --split-send \"%1\"", exePath), exePath, false);
                        AddSub(sendGrp, "02_up7",     "☁ 后台队列分享（7 天）", string.Format("\"{0}\" --upload-bg --days 7 \"%1\"", exePath), exePath, true);
                        AddSub(sendGrp, "03_upcmp",   "☁ 后台 FFmpeg 压缩分享（7 天）", string.Format("\"{0}\" --upload-bg --days 7 --compress \"%1\"", exePath), exePath, false);
                        AddSub(sendGrp, "04_upask",   "☁ 上传并自选天数 / 压缩…", string.Format("\"{0}\" --upload-ask \"%1\"", exePath), exePath, false);
                    }
                    else
                    {
                        AddSub(root, "03_devsend", "📦 发送到我的设备（自动直传 / 切片）", string.Format("\"{0}\" --split-send \"%1\"", exePath), exePath, needSep);
                    }
                    needSep = true;
                }
                if (settings.EnableUnlocker)
                {
                    AddSub(root, "04_unlocknow", "🔓 一键解除占用（静默直通）", string.Format("\"{0}\" --unlock-now \"%1\"", exePath), exePath, needSep);
                    string ulGrp = AddSubGroup(root, "05_unlockgrp", "🔓 更多解锁操作", exePath, false);
                    AddSub(ulGrp, "01_shred",    "💥 解除占用并粉碎（解锁+删除）", string.Format("\"{0}\" --unlock-shred \"%1\"", exePath), exePath, false);
                    AddSub(ulGrp, "02_unlockui", "🔓 打开占用解锁面板…", string.Format("\"{0}\" --unlock \"%1\"", exePath), exePath, false);
                    needSep = true;
                }
                if (settings.EnableQuickTools)
                {
                    AddSub(root, "06_path", "📋 复制完整路径", string.Format("\"{0}\" --copypath \"%1\"", exePath), exePath, needSep);
                    if (isFile)
                    {
                        string toolGrp = AddSubGroup(root, "07_toolgrp", "🛠 更多快捷工具", exePath, false);
                        AddSub(toolGrp, "01_hash",        "🔑 计算 MD5 / SHA256 校验码", string.Format("\"{0}\" --hash \"%1\"", exePath), exePath, false);
                        AddSub(toolGrp, "02_proxylaunch", "🌐 走当前代理启动", string.Format("\"{0}\" --proxy-launch \"%1\"", exePath), exePath, false);
                        AddSub(toolGrp, "03_imgobf",      "🖼 图片混淆 / 解混淆…", string.Format("\"{0}\" --img-obf \"%1\"", exePath), exePath, false);
                        if (settings.EnableMusicRec)
                        {
                            string mrKey = toolGrp + @"\shell\04_musicrec";
                            AddSub(toolGrp, "04_musicrec", "🎵 听歌识曲 / 识别 BGM", string.Format("\"{0}\" --music-rec \"%1\"", exePath), exePath, false);
                            SetSz(mrKey, "AppliesTo", MusicRecService.BuildAppliesToFilter());
                        }
                    }
                    else
                    {
                        string dirGrp = AddSubGroup(root, "07_dirgrp", "🗂 目录整理与打包工具", exePath, false);
                        AddSub(dirGrp, "01_dissolve", "📂 批量解散文件夹…", string.Format("\"{0}\" --dissolve \"%1\"", exePath), exePath, false);
                        AddSub(dirGrp, "02_classify", "🗂 文件夹归档整理…", string.Format("\"{0}\" --classify \"%1\"", exePath), exePath, false);
                        AddSub(dirGrp, "03_latest",   "🕒 筛选最新时间戳文件…", string.Format("\"{0}\" --latest \"%1\"", exePath), exePath, false);
                        AddSub(dirGrp, "04_dirlist",  "📊 生成目录清单 (HTML/CSV)…", string.Format("\"{0}\" --dirlist \"%1\"", exePath), exePath, false);
                        AddSub(dirGrp, "05_aipack",   "📦 项目代码 AI 打包…", string.Format("\"{0}\" --ai-pack \"%1\"", exePath), exePath, false);
                        AddSub(dirGrp, "06_imgobf",   "🖼 图片混淆 / 解混淆…", string.Format("\"{0}\" --img-obf \"%1\"", exePath), exePath, true);
                    }
                    needSep = true;
                }
                AddSub(root, "09_center", "🧰 打开工具箱控制中心", string.Format("\"{0}\" --center", exePath), exePath, needSep);
            }

            // 2. 文件夹空白处 & 桌面空白处（二级分层收敛）
            foreach (string bg in new[] { @"Directory\Background", "DesktopBackground" })
            {
                bool isDirBg = (bg == @"Directory\Background");
                string root = string.Format(@"Software\Classes\{0}\shell\{1}", bg, MenuName);
                SetSz(root, "MUIVerb", "右键菜单工具箱");
                SetSz(root, "Icon", exePath);
                SetSz(root, "SubCommands", "");

                AddSub(root, "01_center", "🧰 打开工具箱控制中心", string.Format("\"{0}\" --center", exePath), exePath, false);
                string hubGrp = AddSubGroup(root, "02_hubgrp", "📥 传输队列与收件箱", exePath, false);
                AddSub(hubGrp, "01_devinbox", "📦 设备直传与云端收件箱", string.Format("\"{0}\" --receive", exePath), exePath, false);
                AddSub(hubGrp, "02_queue",    "📥 查看双泳道传输队列", string.Format("\"{0}\" --queue", exePath), exePath, false);
                AddSub(hubGrp, "03_proxyhub", "🌐 代理与资源中心 (SubProbe)", string.Format("\"{0}\" --proxy-hub", exePath), exePath, true);

                if (settings.EnableFastCopy)
                    AddSub(root, "03_undo", "↩ 撤销上次复制 / 移动", string.Format("\"{0}\" --undo", exePath), exePath, true);
                if (settings.EnableUnlocker && isDirBg)
                {
                    string ulDirGrp = AddSubGroup(root, "04_unlockdirgrp", "🔓 当前目录占用解锁", exePath, true);
                    AddSub(ulDirGrp, "01_unlockdirnow", "🔓 一键解除当前文件夹占用", string.Format("\"{0}\" --unlock-now \"%V\"", exePath), exePath, false);
                    AddSub(ulDirGrp, "02_unlockdir",    "🔓 打开当前文件夹解锁面板…", string.Format("\"{0}\" --unlock \"%V\"", exePath), exePath, false);
                }
                if (settings.EnableQuickTools && isDirBg)
                {
                    string orgGrp = AddSubGroup(root, "05_orgdirgrp", "🗂 整理当前目录", exePath, true);
                    AddSub(orgGrp, "01_dissolve", "📂 解散当前文件夹…", string.Format("\"{0}\" --dissolve \"%V\"", exePath), exePath, false);
                    AddSub(orgGrp, "02_classify", "🗂 归档整理当前目录…", string.Format("\"{0}\" --classify \"%V\"", exePath), exePath, false);
                    AddSub(orgGrp, "03_dirlist",  "📊 生成当前目录清单…", string.Format("\"{0}\" --dirlist \"%V\"", exePath), exePath, false);
                    AddSub(orgGrp, "04_aipack",   "📦 AI 打包当前项目…", string.Format("\"{0}\" --ai-pack \"%V\"", exePath), exePath, false);
                }
            }

            // 3. 顶层外置菜单项（ContextToolbox_01_xxx .. ContextToolbox_NN_xxx，按用户配置顺序紧邻排在「右键菜单工具箱 >」下方）
            if (settings.TopMenuItems != null)
            {
                int seq = 0;
                foreach (var entry in settings.TopMenuItems)
                {
                    if (entry == null || !entry.Enabled) continue;
                    var def = TopMenuCatalog.Find(entry.Id);
                    if (def == null || !TopMenuCatalog.IsModuleEnabled(settings, def.Module)) continue;
                    seq++;
                    string subKey = string.Format("{0}_{1:D2}_{2}", MenuName, seq, def.Id);
                    string label = !string.IsNullOrEmpty(entry.CustomLabel) ? entry.CustomLabel.Trim() : def.DefaultLabel;
                    string normalCmd = string.Format("\"{0}\" {1}", exePath, def.Args);
                    string bgCmd = string.Format("\"{0}\" {1}", exePath, string.IsNullOrEmpty(def.BgArgs) ? def.Args : def.BgArgs);

                    if (def.OnFiles)     AddTopVerb("*", subKey, label, normalCmd, exePath);
                    if (def.OnDirs)      AddTopVerb("Directory", subKey, label, normalCmd, exePath);
                    if (def.OnDirBg)     AddTopVerb(@"Directory\Background", subKey, label, bgCmd, exePath);
                    if (def.OnDesktopBg) AddTopVerb("DesktopBackground", subKey, label, bgCmd, exePath);
                }
            }
        }

        static void AddTopVerb(string cls, string subKey, string label, string cmd, string icon)
        {
            string path = string.Format(@"Software\Classes\{0}\shell\{1}", cls, subKey);
            SetSz(path, "MUIVerb", label);
            SetSz(path, "Icon", icon);
            SetSz(path + @"\command", "", cmd);
        }

        public static void RemoveAllMenus()
        {
            string[] shellParents = new[]
            {
                @"Software\Classes\*\shell",
                @"Software\Classes\Directory\shell",
                @"Software\Classes\Directory\Background\shell",
                @"Software\Classes\DesktopBackground\shell"
            };
            foreach (string par in shellParents)
            {
                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(par, true))
                    {
                        if (k == null) continue;
                        foreach (string sub in k.GetSubKeyNames())
                        {
                            if (string.Equals(sub, MenuName, StringComparison.OrdinalIgnoreCase)
                                || sub.StartsWith(MenuName + "_", StringComparison.OrdinalIgnoreCase))
                            {
                                try { k.DeleteSubKeyTree(sub, false); } catch { }
                            }
                        }
                    }
                }
                catch { }
            }
        }

        static string AddSubGroup(string root, string key, string label, string icon, bool sepBefore)
        {
            string sub = root + @"\shell\" + key;
            SetSz(sub, "MUIVerb", label);
            SetSz(sub, "Icon", icon);
            SetSz(sub, "SubCommands", "");
            if (sepBefore) SetDword(sub, "CommandFlags", 0x20);
            return sub;
        }

        static void AddSub(string root, string key, string label, string cmd, string icon, bool sepBefore)
        {
            string sub = root + @"\shell\" + key;
            SetSz(sub, "MUIVerb", label);
            SetSz(sub, "Icon", icon);
            if (sepBefore) SetDword(sub, "CommandFlags", 0x20);
            SetSz(sub + @"\command", "", cmd);
        }

        static void SetSz(string path, string name, string val)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(path))
                k.SetValue(name, val, RegistryValueKind.String);
        }

        static void SetDword(string path, string name, int val)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(path))
                k.SetValue(name, val, RegistryValueKind.DWord);
        }
    }

    // ---------------------------------------------------------------- 旧版 FastCopyLite 清理助手
    internal static class LegacyFastCopyCleaner
    {
        static readonly string[] ShellParents = new[]
        {
            @"Software\Classes\*\shell",
            @"Software\Classes\Directory\shell",
            @"Software\Classes\Drive\shell",
            @"Software\Classes\Directory\Background\shell",
            @"Software\Classes\DesktopBackground\shell"
        };

        static readonly string[] HardKeys = new[]
        {
            @"Software\Classes\*\shell\FastCopyTo",
            @"Software\Classes\*\shell\FastMoveTo",
            @"Software\Classes\*\shell\FastCopyPath",
            @"Software\Classes\*\shell\FastCopyMD5",
            @"Software\Classes\Directory\shell\FastCopyTo",
            @"Software\Classes\Directory\shell\FastMoveTo",
            @"Software\Classes\Directory\shell\FastCopyPathDir",
            @"Software\Classes\Drive\shell\FastCopyTo",
            @"Software\Classes\Directory\Background\shell\FastCopyUndo",
            @"Software\Classes\DesktopBackground\shell\FastCopyUndo",
            @"Software\Classes\*\shell\AltareVideoShare",
            @"Software\Classes\Directory\Background\shell\AltareVideoShareMgr",
            @"Software\Classes\DesktopBackground\shell\AltareVideoShareMgr"
        };

        static readonly string[] LegacySubkeyTokens = new[]
        {
            "FastCopy", "Altare", "ProjectAIPacker", "DissolveFolder",
            "ClassifyFile", "DirList", "ImageObfuscator", "LatestFile"
        };

        static readonly string[] LegacyCommandTokens = new[]
        {
            "project_ai_packer", "dissolve_folders", "ClassifyFiles.py",
            "DirList.py", "筛选最新文件", "obfuscate.py", "deobfuscate.py",
            "share_video.py", "AltareVideoShare", "FastCopyLite", "FastCopyGUI"
        };

        static bool IsLegacyMenuKey(RegistryKey parentKey, string subName)
        {
            if (string.IsNullOrEmpty(subName)) return false;
            if (subName.StartsWith("ContextToolbox", StringComparison.OrdinalIgnoreCase)) return false;
            foreach (string tok in LegacySubkeyTokens)
            {
                if (subName.IndexOf(tok, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            try
            {
                using (var cmdKey = parentKey.OpenSubKey(subName + @"\command", false))
                {
                    string cmd = cmdKey != null ? (cmdKey.GetValue("") as string) : null;
                    if (!string.IsNullOrEmpty(cmd))
                    {
                        foreach (string tok in LegacyCommandTokens)
                        {
                            if (cmd.IndexOf(tok, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        public static bool IsInstalled()
        {
            try
            {
                if (Process.GetProcessesByName("FastCopyHotkey").Length > 0) return true;
                if (Process.GetProcessesByName("FastCopyGUI").Length > 0) return true;
                if (Process.GetProcessesByName("AltareVideoShare").Length > 0) return true;
                string startupDir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                if (System.IO.File.Exists(System.IO.Path.Combine(startupDir, "FastCopyHotkey.lnk"))) return true;
                if (System.IO.File.Exists(System.IO.Path.Combine(startupDir, "AltareVideoShareDaemon.lnk"))) return true;
                string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (System.IO.Directory.Exists(System.IO.Path.Combine(localApp, "FastCopyLite", "bin"))) return true;
                if (System.IO.Directory.Exists(System.IO.Path.Combine(localApp, "AltareVideoShare", "bin"))) return true;
                using (var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false))
                {
                    if (run != null && (run.GetValue("FastCopyHotkey") != null || run.GetValue("AltareVideoShare") != null)) return true;
                }
                foreach (string hk in HardKeys)
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(hk, false))
                        if (k != null) return true;
                }
                foreach (string par in ShellParents)
                {
                    using (var p = Registry.CurrentUser.OpenSubKey(par, false))
                    {
                        if (p == null) continue;
                        foreach (string sub in p.GetSubKeyNames())
                            if (IsLegacyMenuKey(p, sub)) return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public static string UninstallLegacy(bool removeBinDir)
        {
            int killedProcs = 0;
            int removedKeys = 0;
            bool removedStartup = false;

            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string legacyFcDir = System.IO.Path.Combine(localApp, "FastCopyLite");
            string legacyAltDir = System.IO.Path.Combine(localApp, "AltareVideoShare");
            foreach (string procName in new[] { "FastCopyHotkey", "FastCopyGUI", "AltareVideoShare", "FastCopyEngine", "ClipGuard", "ClipProbe" })
            {
                bool alwaysKill = (procName == "FastCopyHotkey" || procName == "FastCopyGUI" || procName == "AltareVideoShare");
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    try
                    {
                        if (!alwaysKill)
                        {
                            string exe = "";
                            try { exe = p.MainModule.FileName ?? ""; } catch { }
                            if (!exe.StartsWith(legacyFcDir, StringComparison.OrdinalIgnoreCase)
                                && !exe.StartsWith(legacyAltDir, StringComparison.OrdinalIgnoreCase)) continue;
                        }
                        p.Kill();
                        p.WaitForExit(1500);
                        killedProcs++;
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }

            foreach (string hk in HardKeys)
            {
                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(hk, false))
                        if (k == null) continue;
                    Registry.CurrentUser.DeleteSubKeyTree(hk, false);
                    removedKeys++;
                }
                catch { }
            }

            foreach (string par in ShellParents)
            {
                try
                {
                    using (var p = Registry.CurrentUser.OpenSubKey(par, true))
                    {
                        if (p == null) continue;
                        foreach (string sub in p.GetSubKeyNames())
                        {
                            if (IsLegacyMenuKey(p, sub))
                            {
                                try { p.DeleteSubKeyTree(sub, false); removedKeys++; } catch { }
                            }
                        }
                    }
                }
                catch { }
            }

            try
            {
                string startupDir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                foreach (string lnkName in new[] { "FastCopyHotkey.lnk", "AltareVideoShareDaemon.lnk" })
                {
                    string lnk = System.IO.Path.Combine(startupDir, lnkName);
                    if (System.IO.File.Exists(lnk)) { System.IO.File.Delete(lnk); removedStartup = true; }
                }
            }
            catch { }

            try
            {
                using (var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (run != null)
                    {
                        foreach (string vName in new[] { "FastCopyHotkey", "AltareVideoShare", "AltareVideoShareDaemon" })
                        {
                            if (run.GetValue(vName) != null)
                            {
                                run.DeleteValue(vName, false);
                                removedStartup = true;
                            }
                        }
                    }
                }
            }
            catch { }

            bool removedBin = false;
            if (removeBinDir)
            {
                try
                {
                    string legacyBin = System.IO.Path.Combine(legacyFcDir, "bin");
                    if (System.IO.Directory.Exists(legacyBin))
                    {
                        System.IO.Directory.Delete(legacyBin, true);
                        removedBin = true;
                    }
                    string altareBin = System.IO.Path.Combine(legacyAltDir, "bin");
                    if (System.IO.Directory.Exists(altareBin))
                    {
                        System.IO.Directory.Delete(altareBin, true);
                        removedBin = true;
                    }
                }
                catch { }
            }

            return string.Format(
                "已清理旧版散装工具（FastCopyLite / Altare视频分享 / 项目打包 / 散装整理脚本）：\n• 停止旧进程：{0} 个\n• 清除旧右键菜单项：{1} 项\n• 移除旧自启项：{2}\n• 移除旧程序目录(bin)：{3}\n（历史记录、源代码与本机密钥均已安全保留）",
                killedProcs, removedKeys, removedStartup ? "是" : "无", removedBin ? "是" : "无/已保留");
        }
    }

    internal static class UndoConflictPrompt
    {
        public static bool Ask(IWin32Window owner, string summary, string detail, out string mode, out string relocateDir)
        {
            mode = "abort";
            relocateDir = null;

            using (var dlg = new Form
            {
                Text = "⚠ 撤销树冲突检测",
                ClientSize = new Size(520, 290),
                StartPosition = owner != null ? FormStartPosition.CenterParent : FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false
            })
            {
                UiTheme.ApplyFormBase(dlg);
                var lblHead = new Label
                {
                    Location = new Point(16, 14),
                    Size = new Size(488, 40),
                    Font = UiTheme.FontBold(9.6F),
                    ForeColor = UiTheme.Warning,
                    Text = string.IsNullOrEmpty(summary) ? "检测到目标文件状态与操作记录不一致：" : summary
                };
                var txtDetail = new TextBox
                {
                    Location = new Point(16, 58),
                    Size = new Size(488, 124),
                    Multiline = true,
                    ReadOnly = true,
                    ScrollBars = ScrollBars.Vertical,
                    BackColor = Color.White,
                    Font = UiTheme.FontRegular(8.8F),
                    Text = string.IsNullOrEmpty(detail) ? "请确认处理冲突文件的方式，避免误覆盖外部最新修改。" : detail
                };
                var lblTip = new Label
                {
                    Location = new Point(16, 190),
                    Size = new Size(488, 34),
                    Font = UiTheme.FontRegular(8.3F),
                    ForeColor = UiTheme.TextSub,
                    Text = "•「恢复到别的位置」会把冲突项安全转存到你指定的新文件夹，不覆盖现有磁盘文件。"
                };

                string pickedMode = "abort";
                string pickedRelocate = null;

                var btnRelocate = UiTheme.CreateButton("📁 恢复到别的位置…", 16, 238, 152, 34, UiTheme.Primary, Color.White, true);
                btnRelocate.Click += (s, e) =>
                {
                    string dir = FolderPicker.PickFolder("选择冲突文件恢复保存的目标目录");
                    if (string.IsNullOrEmpty(dir)) return;
                    pickedMode = "relocate";
                    pickedRelocate = dir;
                    dlg.DialogResult = DialogResult.OK;
                    dlg.Close();
                };

                var btnSkip = UiTheme.CreateButton("跳过冲突项", 176, 238, 100, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
                btnSkip.Click += (s, e) => { pickedMode = "skip"; dlg.DialogResult = DialogResult.OK; dlg.Close(); };

                var btnForce = UiTheme.CreateButton("强制覆盖", 284, 238, 96, 34, UiTheme.DangerSoft, UiTheme.Danger, false);
                btnForce.Click += (s, e) => { pickedMode = "force"; dlg.DialogResult = DialogResult.OK; dlg.Close(); };

                var btnCancel = UiTheme.CreateButton("取消操作", 392, 238, 112, 34, UiTheme.BtnNeutral, UiTheme.TextSub, false);
                btnCancel.Click += (s, e) => { dlg.DialogResult = DialogResult.Cancel; dlg.Close(); };

                dlg.Controls.AddRange(new Control[] { lblHead, txtDetail, lblTip, btnRelocate, btnSkip, btnForce, btnCancel });
                var dr = owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog();
                if (dr != DialogResult.OK) return false;
                mode = pickedMode;
                relocateDir = pickedRelocate;
                return true;
            }
        }
    }
}
