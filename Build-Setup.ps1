#requires -version 5.1
<#
  Build-Setup.ps1 — 一键编译并打包 右键菜单工具箱（ContextToolbox）
  产物：
    1. dist\ContextToolbox.exe + FastCopyEngine.exe + ClipGuard.exe + ClipProbe.exe ：绿色便携版核心
    2. dist\右键工具箱.exe（及根目录 ContextToolbox-Setup.exe）：
       单文件图形化自解压安装器（内嵌编译好的二进制，免 PowerShell、免 csc.exe、绝不含私人密钥）。
       双击后可选任意磁盘（如 D:\右键工具箱），1 秒自动释放全部 exe + 便携目录结构（config/data/logs/modules/backups）+ 注册右键菜单！
#>
$ErrorActionPreference = 'Stop'
$root      = $PSScriptRoot
$srcDir    = Join-Path $root 'src'
$engineDir = Join-Path $root 'engines'
$distDir   = Join-Path $root 'dist'
$iconPath  = Join-Path $root 'icon.ico'

Write-Host '=== 1. 统一检查并修复 BOM 与 CRLF ===' -ForegroundColor Cyan
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'fix-bom.ps1')

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (-not (Test-Path $csc)) { throw '未找到系统自带 csc.exe' }

if (-not (Test-Path -LiteralPath $iconPath)) {
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'Install-Toolbox.ps1') -BuildOnly
}

Write-Host ''
Write-Host '=== 2. 编译绿色便携版 dist\ContextToolbox.exe + 全部辅助引擎 ===' -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $distDir | Out-Null
$iconArg = if (Test-Path -LiteralPath $iconPath) { @("/win32icon:$iconPath") } else { @() }

$distEngine = Join-Path $distDir 'FastCopyEngine.exe'
$engineSources = @(Get-ChildItem -LiteralPath $engineDir -Filter 'FastCopyEngine*.cs' | Sort-Object Name | Select-Object -ExpandProperty FullName)
$log1 = & $csc /nologo /codepage:65001 /optimize+ /platform:x64 /target:exe `
    /reference:System.Management.dll,System.Runtime.Serialization.dll,System.Windows.Forms.dll `
    /out:$distEngine $iconArg $engineSources 2>&1
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $distEngine)) {
    Write-Host ($log1 -join "`r`n") -ForegroundColor Red; throw "FastCopyEngine 编译失败"
}

$cgCs = Join-Path $engineDir 'ClipGuard.cs'
if (Test-Path -LiteralPath $cgCs) {
    $distCg = Join-Path $distDir 'ClipGuard.exe'
    $logCg = & $csc /nologo /codepage:65001 /optimize+ /platform:x64 /target:exe /out:$distCg $iconArg $cgCs 2>&1
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $distCg)) { Write-Host ($logCg -join "`r`n") -ForegroundColor Red; throw "ClipGuard 编译失败" }
}
$cpCs = Join-Path $engineDir 'ClipProbe.cs'
if (Test-Path -LiteralPath $cpCs) {
    $distCp = Join-Path $distDir 'ClipProbe.exe'
    $logCp = & $csc /nologo /codepage:65001 /optimize+ /platform:x64 /target:exe /out:$distCp $iconArg $cpCs 2>&1
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $distCp)) { Write-Host ($logCp -join "`r`n") -ForegroundColor Red; throw "ClipProbe 编译失败" }
}

$distMain = Join-Path $distDir 'ContextToolbox.exe'
$mainSources = @(Get-ChildItem -LiteralPath $srcDir -Filter '*.cs' | Sort-Object Name | Select-Object -ExpandProperty FullName)
$refs = 'System.dll,System.Core.dll,System.Xml.dll,System.Drawing.dll,System.Windows.Forms.dll,System.Runtime.Serialization.dll,System.IO.Compression.dll,System.IO.Compression.FileSystem.dll'
$log2 = & $csc /nologo /codepage:65001 /optimize+ /platform:x64 /target:winexe `
    /reference:$refs /out:$distMain $iconArg $mainSources 2>&1
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $distMain)) {
    Write-Host ($log2 -join "`r`n") -ForegroundColor Red; throw "ContextToolbox 编译失败"
}
Write-Host ("  ✔ dist\ContextToolbox.exe ({0:N0} B) + FastCopyEngine.exe ({1:N0} B)" -f (Get-Item $distMain).Length, (Get-Item $distEngine).Length) -ForegroundColor Green

Write-Host ''
Write-Host '=== 3. 打包单文件图形化自解压安装器（dist\右键工具箱.exe & ContextToolbox-Setup.exe）===' -ForegroundColor Cyan

# 把编译好的核心二进制压成一个 zip 嵌入安装器（秒解压、免目标机装任何编译器）
$bundleStage = Join-Path ([System.IO.Path]::GetTempPath()) ('ctb_bundle_' + [Guid]::NewGuid().ToString('N').Substring(0,6))
$bundleZip   = $bundleStage + '.zip'
New-Item -ItemType Directory -Force -Path $bundleStage | Out-Null
foreach ($binName in @('ContextToolbox.exe', 'FastCopyEngine.exe', 'ClipGuard.exe', 'ClipProbe.exe')) {
    $bp = Join-Path $distDir $binName
    if (Test-Path -LiteralPath $bp) { Copy-Item -LiteralPath $bp -Destination (Join-Path $bundleStage $binName) -Force }
}
foreach ($extra in @('icon.ico', 'README.md')) {
    $ep = Join-Path $root $extra
    if (Test-Path -LiteralPath $ep) { Copy-Item -LiteralPath $ep -Destination (Join-Path $bundleStage $extra) -Force }
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($bundleStage, $bundleZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Remove-Item -LiteralPath $bundleStage -Recurse -Force -ErrorAction SilentlyContinue

$setupTemplate = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class SingleExeSetup
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [STAThread]
    static int Main()
    {
        try { SetProcessDPIAware(); } catch { }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new SetupWizardForm());
        return 0;
    }
}

internal class SetupWizardForm : Form
{
    TextBox _txtDir;
    CheckBox _chkCleanLegacy, _chkMenu, _chkDesktop, _chkStartup, _chkOpenNow;
    ProgressBar _bar;
    Label _lblStatus;
    Button _btnInstall;

    public SetupWizardForm()
    {
        AutoScaleMode = AutoScaleMode.None;
        Font = new Font("Microsoft YaHei UI", 9F);
        BackColor = Color.FromArgb(246, 248, 250);
        ForeColor = Color.FromArgb(33, 37, 41);
        Text = "右键工具箱 — 单文件便携安装向导";
        ClientSize = new Size(560, 424);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        Load += (s, e) =>
        {
            using (var g = CreateGraphics())
            {
                float sc = g.DpiX / 96.0F;
                if (sc > 1.01F && sc <= 4.0F) Scale(new SizeF(sc, sc));
            }
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            if (Width > wa.Width - 16 || Height > wa.Height - 16)
            {
                AutoScroll = true;
                Size = new Size(Math.Min(Width, wa.Width - 16), Math.Min(Height, wa.Height - 16));
            }
            Location = new Point(wa.Left + Math.Max(0, (wa.Width - Width) / 2), wa.Top + Math.Max(0, (wa.Height - Height) / 2));
        };

        var lblTitle = new Label
        {
            Location = new Point(20, 16), Size = new Size(520, 26),
            Font = new Font("Microsoft YaHei UI", 12F, FontStyle.Bold),
            ForeColor = Color.FromArgb(0, 102, 204),
            Text = "🧰 右键菜单工具箱（单文件绿色自包含版）"
        };
        var lblSub = new Label
        {
            Location = new Point(20, 44), Size = new Size(520, 36),
            ForeColor = Color.FromArgb(100, 110, 120),
            Text = "选择任意磁盘后将自动创建「右键工具箱」目录，所有程序、配置、SQLite 台账、日志及资源下载中心组件均集中存放在该目录内，换电脑拷贝整个文件夹即可带走。"
        };

        // 快捷选盘按钮条
        var lblDrive = new Label { Location = new Point(20, 92), Size = new Size(92, 24), Text = "快捷选磁盘:", TextAlign = ContentAlignment.MiddleLeft };
        var flowDrives = new FlowLayoutPanel { Location = new Point(114, 88), Size = new Size(426, 32), WrapContents = false };
        string defaultDir = @"C:\右键工具箱";
        bool pickedDefault = false;
        foreach (var d in DriveInfo.GetDrives())
        {
            if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
            string rootLetter = d.Name.TrimEnd('\\');
            string target = rootLetter + @"\右键工具箱";
            if (!pickedDefault && rootLetter.Equals("D:", StringComparison.OrdinalIgnoreCase)) { defaultDir = target; pickedDefault = true; }
            var btn = new Button
            {
                Text = rootLetter + " 盘 (" + (d.AvailableFreeSpace / (1024L * 1024 * 1024)) + "GB可用)",
                AutoSize = true, Height = 26, FlatStyle = FlatStyle.Flat, BackColor = Color.White,
                Margin = new Padding(0, 2, 6, 0), Cursor = Cursors.Hand
            };
            btn.Click += (s, e) => { _txtDir.Text = target; };
            flowDrives.Controls.Add(btn);
        }

        var lblPath = new Label { Location = new Point(20, 128), Size = new Size(92, 24), Text = "安装目录:", TextAlign = ContentAlignment.MiddleLeft };
        _txtDir = new TextBox { Location = new Point(114, 126), Size = new Size(346, 24), Text = defaultDir };
        var btnBrowse = new Button
        {
            Location = new Point(468, 125), Size = new Size(72, 26), Text = "浏览...",
            FlatStyle = FlatStyle.Flat, BackColor = Color.White
        };
        btnBrowse.Click += (s, e) =>
        {
            using (var fbd = new FolderBrowserDialog { Description = "选择安装位置（将自动创建或使用「右键工具箱」目录）" })
            {
                if (fbd.ShowDialog(this) == DialogResult.OK)
                {
                    string sel = fbd.SelectedPath.TrimEnd('\\');
                    _txtDir.Text = sel.EndsWith("右键工具箱", StringComparison.OrdinalIgnoreCase) ? sel : Path.Combine(sel, "右键工具箱");
                }
            }
        };

        var boxPreview = new Label
        {
            Location = new Point(20, 162), Size = new Size(520, 56),
            BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle, Padding = new Padding(8, 6, 8, 6),
            Font = new Font("Consolas", 8.5F), ForeColor = Color.FromArgb(60, 70, 80),
            Text = "自动生成目录：config\\ (多云商密钥)  |  data\\ (设置与SQLite台账)  |  logs\\  |  modules\\ (SubProbe/V2rayN)  |  backups\\"
        };

        _chkCleanLegacy = new CheckBox
        {
            Location = new Point(24, 224), Size = new Size(516, 24), Checked = true,
            ForeColor = Color.FromArgb(180, 83, 9),
            Text = "安装前自动卸载旧版散装工具（Altare/FastCopy/项目打包等右键与旧自启，保留配置）"
        };
        _chkMenu    = new CheckBox { Location = new Point(24, 254), Size = new Size(240, 24), Checked = true, Text = "注册 Windows 右键菜单（无需管理员）" };
        _chkDesktop = new CheckBox { Location = new Point(280, 254), Size = new Size(250, 24), Checked = true, Text = "创建桌面快捷方式（打开工具箱）" };
        _chkStartup = new CheckBox { Location = new Point(24, 282), Size = new Size(240, 24), Checked = true, Text = "开机自动静默启动单托盘守护" };
        _chkOpenNow = new CheckBox { Location = new Point(280, 282), Size = new Size(250, 24), Checked = true, Text = "安装完成后立即打开控制中心" };

        _bar = new ProgressBar { Location = new Point(20, 320), Size = new Size(520, 14), Minimum = 0, Maximum = 100 };
        _lblStatus = new Label { Location = new Point(20, 340), Size = new Size(520, 22), ForeColor = Color.FromArgb(90, 100, 110), Text = "准备就绪，点击下方按钮一键部署。" };

        _btnInstall = new Button
        {
            Location = new Point(372, 372), Size = new Size(168, 36),
            Text = "🚀 一键安装并初始化",
            Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold),
            FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(0, 102, 204), ForeColor = Color.White, Cursor = Cursors.Hand
        };
        _btnInstall.FlatAppearance.BorderSize = 0;
        _btnInstall.Click += OnInstallClick;

        var btnClose = new Button
        {
            Location = new Point(282, 372), Size = new Size(80, 36), Text = "关闭",
            FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(232, 236, 240)
        };
        btnClose.FlatAppearance.BorderSize = 0;
        btnClose.Click += (s, e) => Close();

        Controls.AddRange(new Control[]
        {
            lblTitle, lblSub, lblDrive, flowDrives, lblPath, _txtDir, btnBrowse,
            boxPreview, _chkCleanLegacy, _chkMenu, _chkDesktop, _chkStartup, _chkOpenNow, _bar, _lblStatus, btnClose, _btnInstall
        });
    }

    void OnInstallClick(object sender, EventArgs e)
    {
        string targetDir = (_txtDir.Text ?? "").Trim();
        if (string.IsNullOrEmpty(targetDir)) { MessageBox.Show("请选择有效的安装目录。", "提示"); return; }

        _btnInstall.Enabled = false;
        _bar.Value = 10;
        _lblStatus.Text = "正在停止旧版驻留进程并创建便携目录结构...";
        bool doClean = _chkCleanLegacy.Checked, doMenu = _chkMenu.Checked, doDesk = _chkDesktop.Checked, doStart = _chkStartup.Checked, doOpen = _chkOpenNow.Checked;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                foreach (string pn in new[] { "ContextToolbox", "ClipGuard", "FastCopyEngine", "FastCopyHotkey", "FastCopyGUI", "AltareVideoShare" })
                {
                    foreach (var p in Process.GetProcessesByName(pn))
                    {
                        try { p.Kill(); p.WaitForExit(1500); } catch { }
                        finally { try { p.Dispose(); } catch { } }
                    }
                }
                Thread.Sleep(250);

                Directory.CreateDirectory(targetDir);
                foreach (string sub in new[] { "config", "data", "logs", "modules", "backups" })
                    Directory.CreateDirectory(Path.Combine(targetDir, sub));
                File.WriteAllText(Path.Combine(targetDir, "portable.marker"), "portable=1\r\ninstalled=" + DateTime.Now.ToString("s"), Encoding.UTF8);

                Invoke((Action)(() => { _bar.Value = 40; _lblStatus.Text = "正在释放核心程序文件..."; }));

                using (Stream res = Assembly.GetExecutingAssembly().GetManifestResourceStream("bundle.zip"))
                {
                    if (res == null) throw new Exception("安装包内嵌资源缺失");
                    string tmpZip = Path.Combine(Path.GetTempPath(), "ctb_inst_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".zip");
                    try
                    {
                        using (var fs = File.Create(tmpZip)) res.CopyTo(fs);
                        using (var za = ZipFile.OpenRead(tmpZip))
                        {
                            foreach (var entry in za.Entries)
                            {
                                string dest = Path.Combine(targetDir, entry.FullName);
                                string pdir = Path.GetDirectoryName(dest);
                                if (!string.IsNullOrEmpty(pdir)) Directory.CreateDirectory(pdir);
                                entry.ExtractToFile(dest, true);
                            }
                        }
                    }
                    finally { try { File.Delete(tmpZip); } catch { } }
                }

                string mainExe = Path.Combine(targetDir, "ContextToolbox.exe");
                if (doClean)
                {
                    Invoke((Action)(() => { _bar.Value = 62; _lblStatus.Text = "正在清理旧版散装工具右键与旧自启..."; }));
                    var pc = Process.Start(new ProcessStartInfo(mainExe, "--clean-legacy") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = targetDir });
                    if (pc != null) pc.WaitForExit(6000);
                }
                Invoke((Action)(() => { _bar.Value = 78; _lblStatus.Text = "正在初始化右键菜单、快捷方式与守护..."; }));

                if (doMenu)
                {
                    var p = Process.Start(new ProcessStartInfo(mainExe, "--register-menu") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = targetDir });
                    if (p != null) p.WaitForExit(5000);
                }

                if (doStart)
                {
                    try
                    {
                        using (var rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                            if (rk != null) rk.SetValue("ContextToolboxDaemon", "\"" + mainExe + "\" --daemon");
                    }
                    catch { }
                }

                if (doDesk)
                {
                    try
                    {
                        string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                        string lnk = Path.Combine(desk, "右键工具箱.lnk");
                        Type shType = Type.GetTypeFromProgID("WScript.Shell");
                        if (shType != null)
                        {
                            object sh = Activator.CreateInstance(shType);
                            object sc = shType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { lnk });
                            sc.GetType().InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { mainExe });
                            sc.GetType().InvokeMember("Arguments", BindingFlags.SetProperty, null, sc, new object[] { "--center" });
                            sc.GetType().InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { targetDir });
                            sc.GetType().InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { mainExe + ",0" });
                            sc.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
                        }
                    }
                    catch { }
                }

                // 启动后台托盘守护
                Process.Start(new ProcessStartInfo(mainExe, "--daemon") { UseShellExecute = false, WorkingDirectory = targetDir });
                if (doOpen)
                {
                    Thread.Sleep(400);
                    Process.Start(new ProcessStartInfo(mainExe, "--center") { UseShellExecute = false, WorkingDirectory = targetDir });
                }

                Invoke((Action)(() =>
                {
                    _bar.Value = 100;
                    _lblStatus.Text = "✔ 安装完成！已部署到 " + targetDir;
                    MessageBox.Show("右键工具箱已成功部署到：\n" + targetDir + "\n\n所有配置、SQLite 台账与下载组件都将保存在该目录下。", "安装完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    Close();
                }));
            }
            catch (Exception ex)
            {
                Invoke((Action)(() =>
                {
                    _btnInstall.Enabled = true;
                    _lblStatus.Text = "❌ 安装失败：" + ex.Message;
                    MessageBox.Show("安装失败：\n" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }));
            }
        });
    }
}
'@

$setupCs = Join-Path ([System.IO.Path]::GetTempPath()) 'ContextToolbox_SingleExeSetup.cs'
[System.IO.File]::WriteAllText($setupCs, $setupTemplate, (New-Object System.Text.UTF8Encoding($true)))

$setupExe     = Join-Path $root 'ContextToolbox-Setup.exe'
$portableExe  = Join-Path $distDir '右键工具箱.exe'
$setupRefs    = 'System.dll,System.Drawing.dll,System.Windows.Forms.dll,System.IO.Compression.dll,System.IO.Compression.FileSystem.dll'
$resArg       = "/resource:$bundleZip,bundle.zip"

$log3 = & $csc /nologo /codepage:65001 /optimize+ /platform:x64 /target:winexe `
    /reference:$setupRefs $resArg $iconArg /out:$setupExe $setupCs 2>&1
Remove-Item -LiteralPath $setupCs -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $bundleZip -Force -ErrorAction SilentlyContinue
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $setupExe)) {
    Write-Host ($log3 -join "`r`n") -ForegroundColor Red; throw "单文件安装器编译失败"
}

Copy-Item -LiteralPath $setupExe -Destination $portableExe -Force
$sz = (Get-Item -LiteralPath $setupExe).Length
Write-Host ("  ✔ 已生成单文件便携安装器：dist\右键工具箱.exe & ContextToolbox-Setup.exe（{0:N0} 字节，免编译器、零私人密钥）" -f $sz) -ForegroundColor Green
