#requires -version 5.1
<#
  Build-Setup.ps1 — 一键编译并打包 右键菜单工具箱（ContextToolbox）
  产物：
    1. dist\ContextToolbox.exe + FastCopyEngine.exe + ClipGuard.exe + ClipProbe.exe ：绿色便携版核心
    2. dist\ContextToolbox_amd64-Setup.exe（及 dist\右键工具箱.exe / 根目录 ContextToolbox_amd64-Setup.exe）：
       单文件图形化自解压安装器（内嵌编译好的二进制，免 PowerShell、免 csc.exe、绝不含私人密钥）。
       双击后可选任意磁盘（如 D:\右键工具箱），1 秒自动释放全部 exe + 便携目录结构（config/data/logs/modules/backups）+ 注册右键菜单！
#>
param(
    [switch]$SkipSelfTest
)
$ErrorActionPreference = 'Stop'
$root      = $PSScriptRoot
$srcDir    = Join-Path $root 'src'
$engineDir = Join-Path $root 'engines'
$distDir   = Join-Path $root 'dist'
$iconPath  = Join-Path $root 'icon.ico'

$verMatch = [regex]::Match((Get-Content (Join-Path $srcDir 'AutoUpdateEngine.cs') -Raw -Encoding UTF8), 'public\s+const\s+string\s+Version\s*=\s*"([^"]+)"')
$appVersion = if ($verMatch.Success) { $verMatch.Groups[1].Value } else { '1.0.0' }
Write-Host ("=== 构建版本：v{0} ===" -f $appVersion) -ForegroundColor Magenta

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
$log2 = & $csc /nologo /codepage:65001 /optimize+ /platform:x64 /target:winexe /warn:4 /warnaserror+ `
    /reference:$refs /out:$distMain $iconArg $mainSources 2>&1
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $distMain)) {
    Write-Host ($log2 -join "`r`n") -ForegroundColor Red; throw "ContextToolbox 编译失败（含 /warnaserror+ 门禁）"
}
Write-Host ("  ✔ dist\ContextToolbox.exe ({0:N0} B) + FastCopyEngine.exe ({1:N0} B)" -f (Get-Item $distMain).Length, (Get-Item $distEngine).Length) -ForegroundColor Green

if (-not $SkipSelfTest) {
    $selfTestScript = Join-Path $root 'tests\Run-SelfTests.ps1'
    if (Test-Path -LiteralPath $selfTestScript) {
        Write-Host ''
        Write-Host '=== 2.5 发布门禁：运行零依赖自测套件（失败立即中止打包）===' -ForegroundColor Cyan
        & powershell -NoProfile -ExecutionPolicy Bypass -File $selfTestScript
        if ($LASTEXITCODE -ne 0) { throw "发布门禁自测未通过（exit=$LASTEXITCODE），已中止打包！" }
    }
}

Write-Host ''
Write-Host '=== 3. 打包单文件图形化自解压安装器（dist\ContextToolbox_amd64-Setup.exe & dist\右键工具箱.exe）===' -ForegroundColor Cyan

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
$distBinZip = Join-Path $distDir ("ContextToolbox-v{0}-win64-bin.zip" -f $appVersion)
Copy-Item -LiteralPath $bundleZip -Destination $distBinZip -Force
Remove-Item -LiteralPath $bundleStage -Recurse -Force -ErrorAction SilentlyContinue

$setupTemplate = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("右键工具箱安装与无损升级向导")]
[assembly: AssemblyVersion("__APP_VERSION__.0")]
[assembly: AssemblyFileVersion("__APP_VERSION__.0")]

internal static class SingleExeSetup
{
    public const string AppVersion = "__APP_VERSION__";

    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [STAThread]
    static int Main(string[] args)
    {
        try { SetProcessDPIAware(); } catch { }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        string silentUpgradeDir = null;
        if (args != null)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--silent-upgrade", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    silentUpgradeDir = (args[++i] ?? "").Trim().Trim('"');
                }
            }
        }

        if (!string.IsNullOrEmpty(silentUpgradeDir))
        {
            try
            {
                InstallerCore.RunInstallOrUpgrade(silentUpgradeDir, null, null, false, true, true, true, true, true, null);
                return 0;
            }
            catch (Exception ex)
            {
                MessageBox.Show("静默无损升级失败：\n" + ex.Message, "右键工具箱升级错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        Application.Run(new SetupWizardForm());
        return 0;
    }
}

internal class ExistingInstallInfo
{
    public string ExePath;
    public string InstallDir;
    public string DataRoot;
    public bool IsPortable;
}

internal static class InstallerCore
{
    public static ExistingInstallInfo DetectExistingInstall()
    {
        var candidates = new List<string>();
        try
        {
            using (var rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false))
            {
                if (rk != null)
                {
                    string v = rk.GetValue("ContextToolboxDaemon") as string;
                    string exe = ExtractExePath(v);
                    if (!string.IsNullOrEmpty(exe)) candidates.Add(exe);
                }
            }
        }
        catch { }

        foreach (string regSub in new[]
        {
            @"Software\Classes\*\shell\ContextToolbox\shell\open_center\command",
            @"Software\Classes\*\shell\ContextToolbox\command",
            @"Software\Classes\Directory\Background\shell\ContextToolbox\shell\open_center\command"
        })
        {
            try
            {
                using (var rk = Registry.CurrentUser.OpenSubKey(regSub, false))
                {
                    if (rk != null)
                    {
                        string v = rk.GetValue("") as string;
                        string exe = ExtractExePath(v);
                        if (!string.IsNullOrEmpty(exe)) candidates.Add(exe);
                    }
                }
            }
            catch { }
        }

        string localAppBin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ContextToolbox", "bin", "ContextToolbox.exe");
        candidates.Add(localAppBin);

        foreach (string exe in candidates)
        {
            try
            {
                if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) continue;
                string dir = Path.GetDirectoryName(exe).TrimEnd('\\');
                bool isPort = File.Exists(Path.Combine(dir, "portable.marker"));
                string dataRoot = ResolveDataRoot(dir, isPort);
                return new ExistingInstallInfo { ExePath = exe, InstallDir = dir, DataRoot = dataRoot, IsPortable = isPort };
            }
            catch { }
        }
        return null;
    }

    public static string ExtractExePath(string cmd)
    {
        if (string.IsNullOrEmpty(cmd)) return null;
        string s = cmd.Trim();
        if (s.StartsWith("\""))
        {
            int end = s.IndexOf('"', 1);
            if (end > 1) return s.Substring(1, end - 1);
        }
        int exeIdx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0) return s.Substring(0, exeIdx + 4);
        return null;
    }

    public static bool IsAppDataBinDir(string dir)
    {
        string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ContextToolbox", "bin").TrimEnd('\\');
        return string.Equals((dir ?? "").TrimEnd('\\'), expected, StringComparison.OrdinalIgnoreCase);
    }

    public static string ResolveDataRoot(string installDir, bool isPortable)
    {
        string clean = (installDir ?? "").TrimEnd('\\');
        if (isPortable || !IsAppDataBinDir(clean))
            return clean;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ContextToolbox");
    }

    public static void GracefulStopProcesses(string mainExePathIfAny)
    {
        if (!string.IsNullOrEmpty(mainExePathIfAny) && File.Exists(mainExePathIfAny))
        {
            try
            {
                var p = Process.Start(new ProcessStartInfo(mainExePathIfAny, "--quit-daemon") { UseShellExecute = false, CreateNoWindow = true });
                if (p != null) p.WaitForExit(1500);
            }
            catch { }
        }

        // 同时兼容直接通过命名管道向旧版本守护发送 4 字节前缀长度 + {"action":"quit"}
        try
        {
            using (var client = new NamedPipeClientStream(".", "ContextToolbox_DaemonPipe_v1", PipeDirection.InOut))
            {
                client.Connect(500);
                byte[] payload = Encoding.UTF8.GetBytes("{\"action\":\"quit\"}");
                byte[] lenBytes = BitConverter.GetBytes(payload.Length);
                client.Write(lenBytes, 0, 4);
                client.Write(payload, 0, payload.Length);
                client.Flush();
                byte[] ack = new byte[2];
                client.Read(ack, 0, 2);
            }
        }
        catch { }

        for (int wait = 0; wait < 14; wait++)
        {
            var left = Process.GetProcessesByName("ContextToolbox");
            if (left == null || left.Length == 0) break;
            foreach (var p in left) { try { p.Dispose(); } catch { } }
            Thread.Sleep(150);
        }

        foreach (string pn in new[] { "ContextToolbox", "ClipGuard", "ClipProbe", "FastCopyEngine", "FastCopyHotkey", "FastCopyGUI", "AltareVideoShare" })
        {
            foreach (var p in Process.GetProcessesByName(pn))
            {
                try { p.Kill(); p.WaitForExit(1500); } catch { }
                finally { try { p.Dispose(); } catch { } }
            }
        }
        Thread.Sleep(250);
    }

    static void CopyDirMerge(string srcDir, string dstDir, bool overwrite)
    {
        if (!Directory.Exists(srcDir)) return;
        Directory.CreateDirectory(dstDir);
        foreach (string f in Directory.GetFiles(srcDir))
        {
            string dst = Path.Combine(dstDir, Path.GetFileName(f));
            if (overwrite || !File.Exists(dst)) File.Copy(f, dst, true);
        }
        foreach (string sub in Directory.GetDirectories(srcDir))
        {
            CopyDirMerge(sub, Path.Combine(dstDir, Path.GetFileName(sub)), overwrite);
        }
    }

    public static void BackupBeforeUpgrade(string dataRoot, bool isPortable)
    {
        if (string.IsNullOrEmpty(dataRoot) || !Directory.Exists(dataRoot)) return;
        string bakDir = Path.Combine(dataRoot, "backups", "pre_upgrade_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        Directory.CreateDirectory(bakDir);
        string cfgDir = isPortable ? Path.Combine(dataRoot, "config") : dataRoot;
        string datDir = isPortable ? Path.Combine(dataRoot, "data") : dataRoot;

        foreach (string f in new[]
        {
            Path.Combine(datDir, "settings.json"),
            Path.Combine(datDir, "proxy_hub.json"),
            Path.Combine(datDir, "toolbox_audit.db"),
            Path.Combine(datDir, "undo_tree.db"),
            Path.Combine(cfgDir, "secrets.local.json"),
            Path.Combine(cfgDir, "cloud_accounts.json")
        })
        {
            try { if (File.Exists(f)) File.Copy(f, Path.Combine(bakDir, Path.GetFileName(f)), true); } catch { }
        }
    }

    public static void MigrateExistingData(ExistingInstallInfo oldInfo, string newInstallDir, bool newIsPortable)
    {
        if (oldInfo == null || string.IsNullOrEmpty(oldInfo.DataRoot) || !Directory.Exists(oldInfo.DataRoot)) return;
        string newRoot = ResolveDataRoot(newInstallDir, newIsPortable);
        if (string.Equals(oldInfo.DataRoot.TrimEnd('\\'), newRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;

        string oldCfg = oldInfo.IsPortable ? Path.Combine(oldInfo.DataRoot, "config") : oldInfo.DataRoot;
        string oldDat = oldInfo.IsPortable ? Path.Combine(oldInfo.DataRoot, "data") : oldInfo.DataRoot;
        string oldMod = Path.Combine(oldInfo.DataRoot, "modules");

        string newCfg = newIsPortable ? Path.Combine(newRoot, "config") : newRoot;
        string newDat = newIsPortable ? Path.Combine(newRoot, "data") : newRoot;
        string newMod = Path.Combine(newRoot, "modules");

        Directory.CreateDirectory(newCfg);
        Directory.CreateDirectory(newDat);

        foreach (string name in new[] { "secrets.local.json", "cloud_accounts.json" })
        {
            string s = Path.Combine(oldCfg, name);
            string d = Path.Combine(newCfg, name);
            if (File.Exists(s) && !File.Exists(d)) File.Copy(s, d, true);
        }
        foreach (string name in new[] { "settings.json", "proxy_hub.json", "history.json", "cloud_history.json", "transfer_queue.json", "toolbox_audit.db", "undo_tree.db" })
        {
            string s = Path.Combine(oldDat, name);
            string d = Path.Combine(newDat, name);
            if (File.Exists(s) && !File.Exists(d)) File.Copy(s, d, true);
        }
        CopyDirMerge(oldMod, newMod, false);
    }

    public static void RunInstallOrUpgrade(
        string targetDir,
        ExistingInstallInfo existing,
        Action<int, string> onProgress,
        bool migrateOldData,
        bool doCleanLegacy,
        bool doMenu,
        bool doDesktop,
        bool doStartup,
        bool doOpenNow,
        bool? justUpgradedOverride)
    {
        string cleanTarget = targetDir.Trim().TrimEnd('\\');
        bool isUpgradeSameDir = existing != null && string.Equals(existing.InstallDir, cleanTarget, StringComparison.OrdinalIgnoreCase);
        bool willBePortable = !IsAppDataBinDir(cleanTarget);

        if (onProgress != null) onProgress(10, "正在优雅关闭旧版驻留进程并备份配置...");
        GracefulStopProcesses(existing != null ? existing.ExePath : Path.Combine(cleanTarget, "ContextToolbox.exe"));

        string activeDataRoot = ResolveDataRoot(cleanTarget, willBePortable);
        if (isUpgradeSameDir || File.Exists(Path.Combine(cleanTarget, "ContextToolbox.exe")))
            BackupBeforeUpgrade(activeDataRoot, willBePortable);

        Directory.CreateDirectory(cleanTarget);
        if (willBePortable)
        {
            foreach (string sub in new[] { "config", "data", "logs", "modules", "backups" })
                Directory.CreateDirectory(Path.Combine(cleanTarget, sub));
            string marker = Path.Combine(cleanTarget, "portable.marker");
            if (!File.Exists(marker))
                File.WriteAllText(marker, "portable=1\r\ninstalled=" + DateTime.Now.ToString("s"), Encoding.UTF8);
        }

        if (migrateOldData && existing != null && !isUpgradeSameDir)
        {
            if (onProgress != null) onProgress(26, "正在迁移原目录配置、密钥与台账...");
            MigrateExistingData(existing, cleanTarget, willBePortable);
        }

        if (onProgress != null) onProgress(44, "正在释放核心二进制文件（零配置覆盖）...");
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
                        string entryName = Path.GetFileName(entry.FullName);
                        if (string.IsNullOrEmpty(entryName)) continue;
                        // 安全保护：绝不写入任何 config/data/db 文件
                        string low = entry.FullName.ToLowerInvariant();
                        if (low.Contains("secrets") || low.EndsWith(".db") || low.EndsWith(".json") || low.EndsWith(".enc")) continue;
                        string dest = Path.Combine(cleanTarget, entry.FullName);
                        string pdir = Path.GetDirectoryName(dest);
                        if (!string.IsNullOrEmpty(pdir)) Directory.CreateDirectory(pdir);
                        entry.ExtractToFile(dest, true);
                    }
                }
            }
            finally { try { File.Delete(tmpZip); } catch { } }
        }

        string mainExe = Path.Combine(cleanTarget, "ContextToolbox.exe");
        if (doCleanLegacy)
        {
            if (onProgress != null) onProgress(64, "正在清理旧版散装工具右键与旧自启...");
            var pc = Process.Start(new ProcessStartInfo(mainExe, "--clean-legacy") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = cleanTarget });
            if (pc != null) pc.WaitForExit(6000);
        }

        if (onProgress != null) onProgress(80, "正在刷新右键菜单、快捷方式与托盘守护...");
        if (doMenu)
        {
            var p = Process.Start(new ProcessStartInfo(mainExe, "--register-menu") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = cleanTarget });
            if (p != null) p.WaitForExit(5000);
        }

        if (doStartup)
        {
            try
            {
                using (var rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                    if (rk != null) rk.SetValue("ContextToolboxDaemon", "\"" + mainExe + "\" --daemon");
            }
            catch { }
        }

        if (doDesktop)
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
                    sc.GetType().InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { cleanTarget });
                    sc.GetType().InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { mainExe + ",0" });
                    sc.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
                }
            }
            catch { }
        }

        Process.Start(new ProcessStartInfo(mainExe, "--daemon") { UseShellExecute = false, WorkingDirectory = cleanTarget });
        if (doOpenNow)
        {
            Thread.Sleep(400);
            bool upgradedFlag = justUpgradedOverride.HasValue ? justUpgradedOverride.Value : (isUpgradeSameDir || (migrateOldData && existing != null));
            string cArgs = upgradedFlag ? "--center --just-upgraded" : "--center";
            Process.Start(new ProcessStartInfo(mainExe, cArgs) { UseShellExecute = false, WorkingDirectory = cleanTarget });
        }
    }
}

internal class SetupWizardForm : Form
{
    readonly ExistingInstallInfo _existing;
    TextBox _txtDir;
    Label _lblModeBanner;
    CheckBox _chkMigrateOld, _chkCleanLegacy, _chkMenu, _chkDesktop, _chkStartup, _chkOpenNow;
    ProgressBar _bar;
    Label _lblStatus;
    Button _btnInstall;

    public SetupWizardForm()
    {
        _existing = InstallerCore.DetectExistingInstall();
        bool isUpgrade = _existing != null;

        AutoScaleMode = AutoScaleMode.None;
        Font = new Font("Microsoft YaHei UI", 9F);
        BackColor = Color.FromArgb(246, 248, 250);
        ForeColor = Color.FromArgb(33, 37, 41);
        Text = "右键工具箱 v" + SingleExeSetup.AppVersion + (isUpgrade ? " — 就地无损升级向导" : " — 单文件便携安装向导");
        ClientSize = new Size(572, 462);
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
            Location = new Point(20, 14), Size = new Size(532, 26),
            Font = new Font("Microsoft YaHei UI", 12F, FontStyle.Bold),
            ForeColor = Color.FromArgb(0, 102, 204),
            Text = "🧰 右键菜单工具箱 v" + SingleExeSetup.AppVersion + "（单文件绿色自包含版）"
        };

        _lblModeBanner = new Label
        {
            Location = new Point(20, 44), Size = new Size(532, 38),
            Padding = new Padding(8, 5, 8, 5),
            BackColor = isUpgrade ? Color.FromArgb(228, 246, 236) : Color.FromArgb(236, 243, 254),
            ForeColor = isUpgrade ? Color.FromArgb(21, 128, 61) : Color.FromArgb(30, 64, 175),
            Font = new Font("Microsoft YaHei UI", 8.6F),
            Text = isUpgrade
                ? ("🔄 检测到本机已安装（" + _existing.InstallDir + "），已自动锁定为【就地无损升级】模式：\n仅覆盖程序文件并自动备份，完整保留设置、密钥、OAuth 账号、台账与已下载组件。")
                : "选择任意磁盘后将自动创建「右键工具箱」目录，所有程序、配置、SQLite 台账、日志及组件均集中存放在该目录内，换电脑打包文件夹即可带走。"
        };

        var lblDrive = new Label { Location = new Point(20, 92), Size = new Size(92, 24), Text = "快捷选磁盘:", TextAlign = ContentAlignment.MiddleLeft };
        var flowDrives = new FlowLayoutPanel { Location = new Point(114, 88), Size = new Size(438, 32), WrapContents = false };
        string defaultDir = isUpgrade ? _existing.InstallDir : @"C:\右键工具箱";
        bool pickedDefault = isUpgrade;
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
            btn.Click += (s, e) => { _txtDir.Text = target; UpdateMigrateVisibility(); };
            flowDrives.Controls.Add(btn);
        }

        var lblPath = new Label { Location = new Point(20, 128), Size = new Size(92, 24), Text = "安装目录:", TextAlign = ContentAlignment.MiddleLeft };
        _txtDir = new TextBox { Location = new Point(114, 126), Size = new Size(358, 24), Text = defaultDir };
        _txtDir.TextChanged += (s, e) => UpdateMigrateVisibility();

        var btnBrowse = new Button
        {
            Location = new Point(480, 125), Size = new Size(72, 26), Text = "浏览...",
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
            Location = new Point(20, 162), Size = new Size(532, 54),
            BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle, Padding = new Padding(8, 6, 8, 6),
            Font = new Font("Consolas", 8.5F), ForeColor = Color.FromArgb(60, 70, 80),
            Text = "保护目录：config\\ (多云商/OAuth密钥) | data\\ (设置与SQLite台账) | modules\\ (SubProbe/V2rayN) | backups\\pre_upgrade_*"
        };

        _chkMigrateOld = new CheckBox
        {
            Location = new Point(24, 224), Size = new Size(528, 24), Checked = true, Visible = false,
            ForeColor = Color.FromArgb(0, 102, 204),
            Text = "目标目录与原安装目录不同：一键迁移原配置、密钥、OAuth 账号、台账与组件到新目录"
        };

        _chkCleanLegacy = new CheckBox
        {
            Location = new Point(24, 252), Size = new Size(528, 24), Checked = !isUpgrade,
            ForeColor = Color.FromArgb(180, 83, 9),
            Text = "清理早期散装旧版工具（Altare/FastCopyLite/独立批处理脚本右键与旧自启，保留历史记录）"
        };
        _chkMenu    = new CheckBox { Location = new Point(24, 282), Size = new Size(250, 24), Checked = true, Text = "注册 / 更新 Windows 右键菜单" };
        _chkDesktop = new CheckBox { Location = new Point(290, 282), Size = new Size(256, 24), Checked = true, Text = "创建桌面快捷方式（打开工具箱）" };
        _chkStartup = new CheckBox { Location = new Point(24, 310), Size = new Size(250, 24), Checked = true, Text = "开机自动静默启动单托盘守护" };
        _chkOpenNow = new CheckBox { Location = new Point(290, 310), Size = new Size(256, 24), Checked = true, Text = "完成后立即打开控制中心" };

        _bar = new ProgressBar { Location = new Point(20, 352), Size = new Size(532, 14), Minimum = 0, Maximum = 100 };
        _lblStatus = new Label
        {
            Location = new Point(20, 372), Size = new Size(532, 22),
            ForeColor = Color.FromArgb(90, 100, 110),
            Text = isUpgrade ? "准备就绪：将执行无损覆盖升级并自动备份原配置。" : "准备就绪，点击下方按钮一键部署。"
        };

        _btnInstall = new Button
        {
            Location = new Point(372, 408), Size = new Size(180, 36),
            Text = isUpgrade ? "🔄 一键无损覆盖升级" : "🚀 一键安装并初始化",
            Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold),
            FlatStyle = FlatStyle.Flat, BackColor = isUpgrade ? Color.FromArgb(22, 163, 74) : Color.FromArgb(0, 102, 204),
            ForeColor = Color.White, Cursor = Cursors.Hand
        };
        _btnInstall.FlatAppearance.BorderSize = 0;
        _btnInstall.Click += OnInstallClick;

        var btnClose = new Button
        {
            Location = new Point(282, 408), Size = new Size(80, 36), Text = "关闭",
            FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(232, 236, 240)
        };
        btnClose.FlatAppearance.BorderSize = 0;
        btnClose.Click += (s, e) => Close();

        Controls.AddRange(new Control[]
        {
            lblTitle, _lblModeBanner, lblDrive, flowDrives, lblPath, _txtDir, btnBrowse,
            boxPreview, _chkMigrateOld, _chkCleanLegacy, _chkMenu, _chkDesktop, _chkStartup, _chkOpenNow, _bar, _lblStatus, btnClose, _btnInstall
        });
        UpdateMigrateVisibility();
    }

    void UpdateMigrateVisibility()
    {
        if (_existing == null) { _chkMigrateOld.Visible = false; return; }
        string cur = (_txtDir.Text ?? "").Trim().TrimEnd('\\');
        bool diff = !string.Equals(cur, _existing.InstallDir, StringComparison.OrdinalIgnoreCase);
        _chkMigrateOld.Visible = diff;
    }

    void OnInstallClick(object sender, EventArgs e)
    {
        string targetDir = (_txtDir.Text ?? "").Trim();
        if (string.IsNullOrEmpty(targetDir)) { MessageBox.Show("请选择有效的安装目录。", "提示"); return; }

        _btnInstall.Enabled = false;
        _bar.Value = 8;
        bool doMig = _chkMigrateOld.Visible && _chkMigrateOld.Checked;
        bool doClean = _chkCleanLegacy.Checked, doMenu = _chkMenu.Checked, doDesk = _chkDesktop.Checked, doStart = _chkStartup.Checked, doOpen = _chkOpenNow.Checked;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                InstallerCore.RunInstallOrUpgrade(
                    targetDir, _existing,
                    (pct, msg) =>
                    {
                        if (!IsDisposed && IsHandleCreated)
                            Invoke((Action)(() => { _bar.Value = Math.Max(0, Math.Min(100, pct)); _lblStatus.Text = msg; }));
                    },
                    doMig, doClean, doMenu, doDesk, doStart, doOpen, null);

                Invoke((Action)(() =>
                {
                    _bar.Value = 100;
                    _lblStatus.Text = "✔ 部署完成：" + targetDir;
                    MessageBox.Show(
                        (_existing != null ? "右键工具箱 v" + SingleExeSetup.AppVersion + " 无损升级完成！\n\n目标目录：" : "右键工具箱 v" + SingleExeSetup.AppVersion + " 已成功部署到：\n")
                        + targetDir + "\n\n原有设置、S3/OAuth 密钥、SQLite 台账与已下载组件均已完整保留。",
                        "完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    Close();
                }));
            }
            catch (Exception ex)
            {
                Invoke((Action)(() =>
                {
                    _btnInstall.Enabled = true;
                    _lblStatus.Text = "❌ 部署失败：" + ex.Message;
                    MessageBox.Show("操作失败：\n" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }));
            }
        });
    }
}
'@

$setupCs = Join-Path ([System.IO.Path]::GetTempPath()) 'ContextToolbox_SingleExeSetup.cs'
$setupCode = $setupTemplate.Replace('__APP_VERSION__', $appVersion)
[System.IO.File]::WriteAllText($setupCs, $setupCode, (New-Object System.Text.UTF8Encoding($true)))

$distSetupExe = Join-Path $distDir 'ContextToolbox_amd64-Setup.exe'
$portableExe  = Join-Path $distDir '右键工具箱.exe'
$setupRefs    = 'System.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll,System.IO.Compression.dll,System.IO.Compression.FileSystem.dll'
$resArg       = "/resource:$bundleZip,bundle.zip"

$log3 = & $csc /nologo /codepage:65001 /optimize+ /platform:x64 /target:winexe `
    /reference:$setupRefs $resArg $iconArg /out:$distSetupExe $setupCs 2>&1
Remove-Item -LiteralPath $setupCs -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $bundleZip -Force -ErrorAction SilentlyContinue
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $distSetupExe)) {
    Write-Host ($log3 -join "`r`n") -ForegroundColor Red; throw "单文件安装器编译失败"
}

Copy-Item -LiteralPath $distSetupExe -Destination $portableExe -Force

# 清理仓库根目录历史安装包，防止与 dist\ 产物混用或污染仓库
foreach ($staleName in @('ContextToolbox-Setup.exe', 'ContextToolbox_amd64-Setup.exe')) {
    $stalePath = Join-Path $root $staleName
    if (Test-Path -LiteralPath $stalePath) { Remove-Item -LiteralPath $stalePath -Force -ErrorAction SilentlyContinue }
}

# 生成 SHA256SUMS.txt 供 GitHub Release 自动更新强校验
$sumsPath = Join-Path $distDir 'SHA256SUMS.txt'
$sumsLines = New-Object System.Collections.Generic.List[string]
foreach ($artPath in @($distBinZip, $distSetupExe, $portableExe)) {
    if (Test-Path -LiteralPath $artPath) {
        $h = (Get-FileHash -LiteralPath $artPath -Algorithm SHA256).Hash.ToLowerInvariant()
        $fn = [System.IO.Path]::GetFileName($artPath)
        $sumsLines.Add(("{0}  {1}" -f $h, $fn))
    }
}
[System.IO.File]::WriteAllLines($sumsPath, $sumsLines.ToArray(), (New-Object System.Text.UTF8Encoding($false)))

$sz = (Get-Item -LiteralPath $distSetupExe).Length
Write-Host ("  ✔ 已生成单文件无损安装器：dist\ContextToolbox_amd64-Setup.exe & dist\右键工具箱.exe（{0:N0} 字节）" -f $sz) -ForegroundColor Green
Write-Host ("  ✔ 已生成纯净更新包：{0}" -f [System.IO.Path]::GetFileName($distBinZip)) -ForegroundColor Green
Write-Host ("  ✔ 已生成校验摘要：dist\SHA256SUMS.txt") -ForegroundColor Green
