#requires -version 5.1
<#
  Uninstall-Toolbox.ps1 — 右键菜单工具箱 & 旧版独立右键工具（FastCopyLite / AltareVideoShare / ProjectAIPacker）卸载脚本
  参数：
    -Complete                完全卸载（清理本体与旧版程序、缓存、队列与日志；不删 D:\altare-video-share\config.json）
    -UninstallLegacyFastCopy 同时卸载旧版独立工具（FastCopyLite + AltareVideoShare + ProjectAIPacker）
    -LegacyFastCopyOnly      仅卸载旧版独立工具（保留 ContextToolbox 本体）
    -UninstallLegacy         同 -UninstallLegacyFastCopy
    -LegacyOnly              同 -LegacyFastCopyOnly
#>
param(
    [switch]$Complete,
    [switch]$UninstallLegacyFastCopy,
    [switch]$LegacyFastCopyOnly,
    [switch]$UninstallLegacy,
    [switch]$LegacyOnly
)

$ErrorActionPreference = 'SilentlyContinue'

$ShellParents = @(
    'Software\Classes\*\shell',
    'Software\Classes\Directory\shell',
    'Software\Classes\Drive\shell',
    'Software\Classes\Directory\Background\shell',
    'Software\Classes\DesktopBackground\shell'
)

function Remove-RegistryTreeExact {
    param([string[]]$SubKeys)
    foreach ($hk in $SubKeys) {
        try { [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree($hk, $false) } catch {}
    }
}

function Remove-RegistryMatch {
    param([string[]]$Patterns)
    foreach ($par in $ShellParents) {
        try {
            $k = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($par, $true)
            if ($null -ne $k) {
                foreach ($sub in @($k.GetSubKeyNames())) {
                    foreach ($pat in $Patterns) {
                        if ($sub -like $pat) {
                            try { $k.DeleteSubKeyTree($sub, $false) } catch {}
                            break
                        }
                    }
                }
                $k.Close()
            }
        } catch {}
    }
}

function Remove-LegacyFastCopy {
    param([switch]$RemoveAllData)
    Write-Host '正在卸载旧版 FastCopyLite ...'
    $legacyRoot = Join-Path $env:LOCALAPPDATA 'FastCopyLite'
    foreach ($p in @('FastCopyHotkey', 'FastCopyGUI')) {
        Get-Process $p -ErrorAction SilentlyContinue | Stop-Process -Force
    }
    foreach ($p in @('FastCopyEngine', 'ClipGuard', 'ClipProbe')) {
        Get-Process $p -ErrorAction SilentlyContinue | Where-Object {
            try { $_.Path -like "$legacyRoot*" } catch { $false }
        } | Stop-Process -Force
    }
    Start-Sleep -Milliseconds 300

    Remove-RegistryTreeExact @(
        'Software\Classes\*\shell\FastCopyTo',
        'Software\Classes\*\shell\FastMoveTo',
        'Software\Classes\*\shell\FastCopyPath',
        'Software\Classes\*\shell\FastCopyMD5',
        'Software\Classes\Directory\shell\FastCopyTo',
        'Software\Classes\Directory\shell\FastMoveTo',
        'Software\Classes\Directory\shell\FastCopyPathDir',
        'Software\Classes\Drive\shell\FastCopyTo',
        'Software\Classes\Directory\Background\shell\FastCopyUndo',
        'Software\Classes\DesktopBackground\shell\FastCopyUndo'
    )
    Remove-RegistryMatch @('*FastCopy*')

    $legacyStartup = Join-Path ([Environment]::GetFolderPath('Startup')) 'FastCopyHotkey.lnk'
    if (Test-Path -LiteralPath $legacyStartup) { Remove-Item -LiteralPath $legacyStartup -Force }
    reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v "FastCopyHotkey" /f 2>$null | Out-Null

    if ($RemoveAllData) {
        if (Test-Path -LiteralPath $legacyRoot) { Remove-Item -LiteralPath $legacyRoot -Recurse -Force }
        Write-Host '旧版 FastCopyLite 已完全清除（含旧程序、右键、自启与日志）。'
    } else {
        $legacyBin = Join-Path $legacyRoot 'bin'
        if (Test-Path -LiteralPath $legacyBin) { Remove-Item -LiteralPath $legacyBin -Recurse -Force }
        Write-Host '旧版 FastCopyLite 右键菜单、进程与自启已卸载（撤销历史 history.json 已保留）。'
    }
}

function Remove-LegacyAltareShare {
    param([switch]$RemoveAllData)
    Write-Host '正在卸载旧版 Altare 视频分享 (AltareVideoShare) ...'
    $altareRoot = Join-Path $env:LOCALAPPDATA 'AltareVideoShare'
    Get-Process 'AltareVideoShare' -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 250

    Remove-RegistryTreeExact @(
        'Software\Classes\*\shell\AltareVideoShare',
        'Software\Classes\Directory\Background\shell\AltareVideoShareMgr',
        'Software\Classes\DesktopBackground\shell\AltareVideoShareMgr'
    )
    Remove-RegistryMatch @('*Altare*')

    $altareStartup = Join-Path ([Environment]::GetFolderPath('Startup')) 'AltareVideoShareDaemon.lnk'
    if (Test-Path -LiteralPath $altareStartup) { Remove-Item -LiteralPath $altareStartup -Force }
    reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v "AltareVideoShare" /f 2>$null | Out-Null
    reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v "AltareVideoShareDaemon" /f 2>$null | Out-Null

    if ($RemoveAllData) {
        if (Test-Path -LiteralPath $altareRoot) { Remove-Item -LiteralPath $altareRoot -Recurse -Force }
        Write-Host '旧版 AltareVideoShare 已完全清除（含旧程序、右键、自启与缓存；D:\altare-video-share\config.json 已保留）。'
    } else {
        $altareBin = Join-Path $altareRoot 'bin'
        if (Test-Path -LiteralPath $altareBin) { Remove-Item -LiteralPath $altareBin -Recurse -Force }
        Write-Host '旧版 AltareVideoShare 右键菜单、进程与自启已卸载（历史记录与日志已保留）。'
    }
}

function Remove-LegacyStandaloneMenus {
    Write-Host '正在清理旧版独立脚本右键菜单 (ProjectAIPacker 等) ...'
    Remove-RegistryTreeExact @(
        'Software\Classes\Directory\shell\ProjectAIPacker',
        'Software\Classes\Directory\shell\ProjectAIPackerGUI',
        'Software\Classes\Directory\Background\shell\ProjectAIPacker',
        'Software\Classes\Directory\Background\shell\ProjectAIPackerGUI'
    )
    Remove-RegistryMatch @('ProjectAIPacker*')
}

$doLegacyOnly = ($LegacyFastCopyOnly -or $LegacyOnly)
$doLegacyWithMain = ($UninstallLegacyFastCopy -or $UninstallLegacy)

if ($doLegacyOnly) {
    Remove-LegacyFastCopy -RemoveAllData:$Complete
    Remove-LegacyAltareShare -RemoveAllData:$Complete
    Remove-LegacyStandaloneMenus
    return
}

Write-Host '正在卸载 右键菜单工具箱 (ContextToolbox)...'

foreach ($p in @('ContextToolbox', 'FastCopyEngine', 'ClipGuard', 'ClipProbe')) {
    Get-Process $p -ErrorAction SilentlyContinue | Stop-Process -Force
}
Start-Sleep -Milliseconds 300

# 精确删除主菜单与全部动态外置顶层条目（ContextToolbox、ContextToolbox_01_xxx、ContextToolbox_CopyPath 等）
Remove-RegistryTreeExact @(
    'Software\Classes\*\shell\ContextToolbox',
    'Software\Classes\*\shell\ContextToolbox_CopyPath',
    'Software\Classes\Directory\shell\ContextToolbox',
    'Software\Classes\Directory\shell\ContextToolbox_CopyPath',
    'Software\Classes\Directory\Background\shell\ContextToolbox',
    'Software\Classes\DesktopBackground\shell\ContextToolbox'
)
Remove-RegistryMatch @('ContextToolbox', 'ContextToolbox_*')
Write-Host 'HKCU 右键菜单已清除。'

$startup = Join-Path ([Environment]::GetFolderPath('Startup')) 'ContextToolboxDaemon.lnk'
if (Test-Path -LiteralPath $startup) { Remove-Item -LiteralPath $startup -Force }
Write-Host '开机自启托盘快捷方式已移除。'

if ($doLegacyWithMain -or $Complete) {
    Remove-LegacyFastCopy -RemoveAllData:$Complete
    Remove-LegacyAltareShare -RemoveAllData:$Complete
    Remove-LegacyStandaloneMenus
}

if ($Complete) {
    $appRoot = Join-Path $env:LOCALAPPDATA 'ContextToolbox'
    if (Test-Path -LiteralPath $appRoot) { Remove-Item -LiteralPath $appRoot -Recurse -Force }
    Write-Host '程序缓存、队列记录、撤销树与日志已完全清除（本机密钥未改动）。'
} else {
    Write-Host '卸载完成（设置与历史已保留，重装后可无缝恢复）。'
}
