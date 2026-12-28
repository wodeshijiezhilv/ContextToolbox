#requires -version 5.1
<#
  Install-Toolbox.ps1 — 右键菜单工具箱（ContextToolbox）免依赖编译安装脚本
  编译目标：
    1. %LOCALAPPDATA%\ContextToolbox\bin\FastCopyEngine.exe   （本地高速磁盘 IO 与撤销内核）
    2. %LOCALAPPDATA%\ContextToolbox\bin\ContextToolbox.exe   （单托盘守护 + 双泳道队列 + 控制中心 + Altare + FFmpeg + Unlocker）
  只写入 HKCU，无需管理员权限。
#>
[CmdletBinding()]
param(
    [switch]$BuildOnly,
    [switch]$SkipMenu,
    [switch]$RetireLegacyDaemons
)

$ErrorActionPreference = 'Stop'
$Root      = $PSScriptRoot
$SrcDir    = Join-Path $Root 'src'
$EngineDir = Join-Path $Root 'engines'
$AppRoot   = Join-Path $env:LOCALAPPDATA 'ContextToolbox'
$BinDir    = Join-Path $AppRoot 'bin'
$LogDir    = Join-Path $AppRoot 'logs'
$IconPath  = Join-Path $Root 'icon.ico'

function Write-Info($msg) {
    Write-Host ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $msg)
}

function Ensure-ToolboxIcon([string]$icoPath) {
    if (Test-Path -LiteralPath $icoPath) { return }
    try {
        Add-Type -AssemblyName System.Drawing
        # 绘制 64x64 现代深青蓝圆角工具箱徽标
        $bmp = New-Object System.Drawing.Bitmap(64, 64)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.Clear([System.Drawing.Color]::Transparent)

        $rect = New-Object System.Drawing.Rectangle(2, 2, 60, 60)
        $path = New-Object System.Drawing.Drawing2D.GraphicsPath
        $d = 28
        $path.AddArc($rect.X, $rect.Y, $d, $d, 180, 90)
        $path.AddArc($rect.Right - $d, $rect.Y, $d, $d, 270, 90)
        $path.AddArc($rect.Right - $d, $rect.Bottom - $d, $d, $d, 0, 90)
        $path.AddArc($rect.X, $rect.Bottom - $d, $d, $d, 90, 90)
        $path.CloseFigure()

        $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
            (New-Object System.Drawing.Point(0, 0)),
            (New-Object System.Drawing.Point(64, 64)),
            [System.Drawing.Color]::FromArgb(14, 165, 233),
            [System.Drawing.Color]::FromArgb(15, 76, 156)
        )
        $g.FillPath($brush, $path)

        # 白色工具箱轮廓 + 提手 + 中心闪电/云符号
        $white = [System.Drawing.Brushes]::White
        $penW = New-Object System.Drawing.Pen([System.Drawing.Color]::White, 3.5)
        $g.DrawRectangle($penW, 24, 14, 16, 8)
        $g.FillRectangle($white, 13, 22, 38, 28)

        $accent = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(15, 76, 156))
        $g.FillRectangle($accent, 13, 33, 38, 4)
        $g.FillRectangle($white, 28, 30, 8, 10)

        $msPng = New-Object System.IO.MemoryStream
        $bmp.Save($msPng, [System.Drawing.Imaging.ImageFormat]::Png)
        $pngBytes = $msPng.ToArray()

        $msIco = New-Object System.IO.MemoryStream
        $bw = New-Object System.IO.BinaryWriter($msIco)
        $bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]1)
        $bw.Write([Byte]64); $bw.Write([Byte]64); $bw.Write([Byte]0); $bw.Write([Byte]0)
        $bw.Write([UInt16]1); $bw.Write([UInt16]32)
        $bw.Write([UInt32]$pngBytes.Length); $bw.Write([UInt32]22)
        $bw.Write($pngBytes)
        $bw.Flush()
        [System.IO.File]::WriteAllBytes($icoPath, $msIco.ToArray())

        $bw.Dispose(); $msIco.Dispose(); $msPng.Dispose()
        $accent.Dispose(); $penW.Dispose(); $brush.Dispose(); $path.Dispose(); $g.Dispose(); $bmp.Dispose()
        Write-Info "已生成自定义工具箱图标：$icoPath"
    } catch {
        Write-Info "图标生成跳过：$($_.Exception.Message)"
    }
}

New-Item -ItemType Directory -Force -Path $BinDir, $LogDir | Out-Null
[System.IO.File]::WriteAllText((Join-Path $AppRoot 'source_dir.txt'), $Root, [System.Text.Encoding]::UTF8)

Ensure-ToolboxIcon $IconPath

# 停止旧版工具箱进程（以便更新覆盖 exe）
foreach ($p in @('ContextToolbox', 'FastCopyEngine', 'ClipGuard', 'ClipProbe')) {
    Get-Process $p -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
}
if ($RetireLegacyDaemons) {
    foreach ($old in @('FastCopyHotkey', 'FastCopyGUI', 'AltareVideoShare')) {
        Get-Process $old -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    }
    $startupDir = [Environment]::GetFolderPath('Startup')
    foreach ($lnkName in @('FastCopyHotkey.lnk', 'AltareVideoShareDaemon.lnk')) {
        $pLnk = Join-Path $startupDir $lnkName
        if (Test-Path -LiteralPath $pLnk) { Remove-Item -LiteralPath $pLnk -Force -ErrorAction SilentlyContinue }
    }
    reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v "FastCopyHotkey" /f 2>$null | Out-Null
    foreach ($hk in @(
        'Software\Classes\*\shell\FastCopyTo',
        'Software\Classes\*\shell\FastMoveTo',
        'Software\Classes\*\shell\FastCopyPath',
        'Software\Classes\*\shell\FastCopyMD5',
        'Software\Classes\Directory\shell\FastCopyTo',
        'Software\Classes\Directory\shell\FastMoveTo',
        'Software\Classes\Directory\shell\FastCopyPathDir',
        'Software\Classes\Drive\shell\FastCopyTo',
        'Software\Classes\Directory\Background\shell\FastCopyUndo',
        'Software\Classes\DesktopBackground\shell\FastCopyUndo',
        'Software\Classes\*\shell\AltareVideoShare',
        'Software\Classes\Directory\Background\shell\AltareVideoShareMgr',
        'Software\Classes\DesktopBackground\shell\AltareVideoShareMgr'
    )) {
        try { [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree($hk, $false) } catch {}
    }
    Write-Info '已停用并清理旧版独立托盘与 FastCopyLite / AltareVideoShare 右键菜单（保留历史记录）。'
}
Start-Sleep -Milliseconds 350

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (-not (Test-Path $csc)) { throw '未找到系统自带 csc.exe（.NET Framework 4.x）' }
Write-Info "使用编译器：$csc"

$iconArg = if (Test-Path -LiteralPath $IconPath) { @("/win32icon:$IconPath") } else { @() }

# 1. 编译本地高速引擎 FastCopyEngine.exe
$engineExe = Join-Path $BinDir 'FastCopyEngine.exe'
$engineSources = @(Get-ChildItem -LiteralPath $EngineDir -Filter 'FastCopyEngine*.cs' | Sort-Object Name | Select-Object -ExpandProperty FullName)
$log1 = & $csc /nologo /codepage:65001 /optimize+ /platform:x64 /target:exe `
    /reference:System.Management.dll,System.Runtime.Serialization.dll,System.Windows.Forms.dll `
    /out:$engineExe $iconArg $engineSources 2>&1
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $engineExe)) {
    Write-Host ($log1 -join "`r`n") -ForegroundColor Red
    throw "FastCopyEngine.exe 编译失败"
}
Write-Info "编译成功：$engineExe"

# 1.5 编译剪贴板异常取证与 UU 自动断环守护 ClipGuard.exe & 探针 ClipProbe.exe
$cgCs = Join-Path $EngineDir 'ClipGuard.cs'
if (Test-Path -LiteralPath $cgCs) {
    $cgExe = Join-Path $BinDir 'ClipGuard.exe'
    $logCg = & $csc /nologo /codepage:65001 /optimize+ /platform:x64 /target:exe /out:$cgExe $iconArg $cgCs 2>&1
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $cgExe)) {
        Write-Host ($logCg -join "`r`n") -ForegroundColor Red
        throw "ClipGuard.exe 编译失败"
    }
    Write-Info "编译成功：$cgExe"
}
$cpCs = Join-Path $EngineDir 'ClipProbe.cs'
if (Test-Path -LiteralPath $cpCs) {
    $cpExe = Join-Path $BinDir 'ClipProbe.exe'
    $logCp = & $csc /nologo /codepage:65001 /optimize+ /platform:x64 /target:exe /out:$cpExe $iconArg $cpCs 2>&1
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $cpExe)) {
        Write-Host ($logCp -join "`r`n") -ForegroundColor Red
        throw "ClipProbe.exe 编译失败"
    }
    Write-Info "编译成功：$cpExe"
}

# 硬件检测（供 FastCopyEngine 按 SSD/HDD 自适应线程数）
try {
    $fcRoot = Join-Path $env:LOCALAPPDATA 'FastCopyLite'
    New-Item -ItemType Directory -Force -Path $fcRoot | Out-Null
    $hwJson = Join-Path $fcRoot 'hardware.json'
    if (-not (Test-Path -LiteralPath $hwJson)) {
        $isSsd = (Get-PhysicalDisk -ErrorAction SilentlyContinue | Where-Object MediaType -eq 'SSD' | Measure-Object).Count -gt 0
        @{isSsdSystem=$isSsd; detected=(Get-Date -Format o); mtSsd=64; mtHdd=16} | ConvertTo-Json | Set-Content -Path $hwJson -Encoding UTF8
    }
} catch {}

# 2. 编译统一主程序 ContextToolbox.exe
$mainExe = Join-Path $BinDir 'ContextToolbox.exe'
$mainSources = @(Get-ChildItem -LiteralPath $SrcDir -Filter '*.cs' | Sort-Object Name | Select-Object -ExpandProperty FullName)
$refs = 'System.dll,System.Core.dll,System.Xml.dll,System.Drawing.dll,System.Windows.Forms.dll,System.Runtime.Serialization.dll,System.IO.Compression.dll,System.IO.Compression.FileSystem.dll'
$log2 = & $csc /nologo /codepage:65001 /optimize+ /platform:x64 /target:winexe `
    /reference:$refs /out:$mainExe $iconArg $mainSources 2>&1
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $mainExe)) {
    Write-Host ($log2 -join "`r`n") -ForegroundColor Red
    throw "ContextToolbox.exe 编译失败"
}
Write-Info "编译成功：$mainExe"

if (-not $BuildOnly -and -not $SkipMenu) {
    # 调用主程序按统一配置写入 HKCU 右键菜单
    & $mainExe --register-menu
    Write-Info 'HKCU 统一右键菜单「右键菜单工具箱」已注册（可在设置里随时勾选开关模块）'

    # 注册开机自启单托盘守护
    try {
        $wsh = New-Object -ComObject WScript.Shell
        $startup = Join-Path ([Environment]::GetFolderPath('Startup')) 'ContextToolboxDaemon.lnk'
        $lnk = $wsh.CreateShortcut($startup)
        $lnk.TargetPath = $mainExe
        $lnk.Arguments = '--daemon'
        $lnk.WorkingDirectory = $BinDir
        $lnk.WindowStyle = 7
        $lnk.Save()
        Start-Process -FilePath $mainExe -ArgumentList '--daemon' -WindowStyle Hidden
        Write-Info '统一单托盘守护已启动，并加入开机自启！'
    } catch {
        Write-Info "开机自启跳过：$($_.Exception.Message)"
    }
}

Write-Info '安装完成！双击右下角工具箱托盘图标，或任意文件右键 ->「右键菜单工具箱」即可体验。'
