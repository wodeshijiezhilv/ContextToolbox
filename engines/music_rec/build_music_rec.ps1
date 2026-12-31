#requires -version 5.1
param(
    [string]$GoExe = "",
    [string]$OutDir = "",
    [switch]$DeployToPortableDir
)
$ErrorActionPreference = 'Stop'
$projDir = $PSScriptRoot
if ([string]::IsNullOrEmpty($OutDir)) {
    $OutDir = Join-Path $projDir 'dist'
}

if ([string]::IsNullOrEmpty($GoExe)) {
    $cmd = Get-Command go -ErrorAction SilentlyContinue
    if ($cmd) { $GoExe = $cmd.Source }
}
if ([string]::IsNullOrEmpty($GoExe) -or -not (Test-Path -LiteralPath $GoExe)) {
    throw "Go compiler not found. Install Go 1.26+ or pass -GoExe <path\to\go.exe>."
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$outExe = Join-Path $OutDir 'MusicRecEngine.exe'

Push-Location $projDir
try {
    $env:CGO_ENABLED = '0'
    $env:GOOS = 'windows'
    $env:GOARCH = 'amd64'
    Write-Host "Building MusicRecEngine.exe with $GoExe ..." -ForegroundColor Cyan
    & $GoExe build -trimpath -ldflags='-s -w' -o $outExe .
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $outExe)) {
        throw "go build failed (exit=$LASTEXITCODE)"
    }
}
finally {
    Pop-Location
}

foreach ($doc in @('LICENSE', 'THIRD_PARTY_NOTICES.txt')) {
    $srcDoc = Join-Path $projDir $doc
    if (Test-Path -LiteralPath $srcDoc) {
        Copy-Item -LiteralPath $srcDoc -Destination (Join-Path $OutDir $doc) -Force
    }
}

$hash = (Get-FileHash -LiteralPath $outExe -Algorithm SHA256).Hash.ToLowerInvariant()
$size = (Get-Item -LiteralPath $outExe).Length
Write-Host ("  [OK] {0} ({1:N0} bytes) SHA256={2}" -f $outExe, $size, $hash) -ForegroundColor Green

if ($DeployToPortableDir -and (Test-Path 'D:\右键工具箱')) {
    $modDir = 'D:\右键工具箱\modules\music_rec'
    New-Item -ItemType Directory -Force -Path $modDir | Out-Null
    Copy-Item -LiteralPath $outExe -Destination (Join-Path $modDir 'MusicRecEngine.exe') -Force
    foreach ($doc in @('LICENSE', 'THIRD_PARTY_NOTICES.txt')) {
        $srcDoc = Join-Path $OutDir $doc
        if (Test-Path -LiteralPath $srcDoc) {
            Copy-Item -LiteralPath $srcDoc -Destination (Join-Path $modDir $doc) -Force
        }
    }
    Write-Host "  [OK] Deployed to $modDir" -ForegroundColor Green
}
