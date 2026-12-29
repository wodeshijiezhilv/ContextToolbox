#requires -version 5.1
# ContextToolbox 轻量零依赖自测入口（BOM/CRLF 检查 + 全源码 /warn:4 零警告编译 + 核心单测）
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$srcDir = Join-Path $root 'src'

Write-Host '=== 1. BOM / CRLF 编码卫生检查 ===' -ForegroundColor Cyan
$bomOut = & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'fix-bom.ps1') -CheckOnly 2>&1
$bomText = ($bomOut -join "`r`n")
if ($bomText -match 'Needs fix:\s*([1-9]\d*)') {
    Write-Host $bomText -ForegroundColor Red
    throw "检测到未规范化 BOM/CRLF 的文件，请先运行 fix-bom.ps1"
}
Write-Host '  [PASS] 全部 .cs / .ps1 / .bat 文件 BOM 与 CRLF 均符合规范' -ForegroundColor Green

Write-Host ''
Write-Host '=== 2. 全量源码 /warn:4 编译与自测链接 ===' -ForegroundColor Cyan
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (-not (Test-Path $csc)) { throw '未找到系统自带 csc.exe' }

$srcFiles = @(Get-ChildItem -LiteralPath $srcDir -Filter '*.cs' | Sort-Object Name | Select-Object -ExpandProperty FullName)
$testFile = Join-Path $PSScriptRoot 'SelfTestRunner.cs'
$tmpExe = Join-Path $env:TEMP ('ctb_selftest_' + [Guid]::NewGuid().ToString('N').Substring(0, 8) + '.exe')

try {
    $compOut = & $csc /nologo /target:exe /platform:x64 /optimize+ /codepage:65001 /warn:4 /warnaserror+ `
        /main:ContextToolbox.SelfTests.SelfTestRunner /out:$tmpExe `
        /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
        /r:System.Runtime.Serialization.dll /r:System.Xml.dll /r:System.Net.Http.dll `
        /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll `
        $srcFiles $testFile 2>&1

    if ($LASTEXITCODE -ne 0) {
        Write-Host ($compOut -join "`r`n") -ForegroundColor Red
        throw "编译未通过 /warn:4 /warnaserror+（exit=$LASTEXITCODE）"
    }
    Write-Host '  [PASS] 全部源码 + 自测套件 /warn:4 /warnaserror+ 零警告通过' -ForegroundColor Green

    Write-Host ''
    Write-Host '=== 3. 执行核心功能自测 ===' -ForegroundColor Cyan
    & $tmpExe
    if ($LASTEXITCODE -ne 0) {
        throw "自测用例存在失败（exit=$LASTEXITCODE）"
    }
}
finally {
    if (Test-Path -LiteralPath $tmpExe) { Remove-Item -LiteralPath $tmpExe -Force -ErrorAction SilentlyContinue }
}
