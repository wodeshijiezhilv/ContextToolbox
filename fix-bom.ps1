#requires -version 5.1
# Pure-ASCII BOM & CRLF normalizer (safe in Windows PowerShell 5.1 even without BOM)
# Rules:
#   .ps1 / .cs -> UTF-8 with BOM + CRLF
#   .bat       -> UTF-8 without BOM + CRLF
param(
    [switch]$CheckOnly,
    [switch]$Quiet
)

$dir = $PSScriptRoot
$files = Get-ChildItem -LiteralPath $dir -Recurse -File | Where-Object {
    $_.Extension -in '.ps1', '.cs', '.bat' -and
    $_.FullName -notmatch '\\(bin|obj|dist|backups|\.git)\\'
} | Sort-Object FullName

$fixed = 0
$ok = 0

foreach ($f in $files) {
    $rel = $f.FullName.Substring($dir.Length).TrimStart('\')
    $bytes = [IO.File]::ReadAllBytes($f.FullName)
    $hasBom = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
    $start = if ($hasBom) { 3 } else { 0 }
    $text = [Text.Encoding]::UTF8.GetString($bytes, $start, $bytes.Length - $start)
    $hasBareLf = ($text.Replace("`r`n", "") -match "`n")
    $needBom = ($f.Extension -in '.ps1', '.cs')
    $bomBad = ($needBom -and -not $hasBom) -or (-not $needBom -and $hasBom)

    if (-not $bomBad -and -not $hasBareLf) {
        if (-not $Quiet) { Write-Host ("  [OK]  {0}" -f $rel) -ForegroundColor Gray }
        $ok++
        continue
    }

    $reasons = @()
    if ($needBom -and -not $hasBom) { $reasons += "add UTF-8 BOM" }
    if (-not $needBom -and $hasBom) { $reasons += "strip BOM" }
    if ($hasBareLf) { $reasons += "LF->CRLF" }

    if ($CheckOnly) {
        if (-not $Quiet) { Write-Host ("  [BAD] {0}  ({1})" -f $rel, ($reasons -join ", ")) -ForegroundColor Red }
        $fixed++
        continue
    }

    $normalized = $text.Replace("`r`n", "`n").Replace("`r", "`n").Replace("`n", "`r`n")
    $utf8 = New-Object System.Text.UTF8Encoding($needBom)
    [IO.File]::WriteAllText($f.FullName, $normalized, $utf8)
    if (-not $Quiet) { Write-Host ("  [FIX] {0}  ({1})" -f $rel, ($reasons -join ", ")) -ForegroundColor Yellow }
    $fixed++
}

if (-not $Quiet) {
    Write-Host ""
    if ($CheckOnly) { Write-Host ("Check done! Needs fix: {0}, OK: {1}" -f $fixed, $ok) -ForegroundColor Cyan }
    else { Write-Host ("Done! Fixed {0}, OK {1}" -f $fixed, $ok) -ForegroundColor Green }
}
