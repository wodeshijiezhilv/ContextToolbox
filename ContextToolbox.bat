@echo off
cd /d "%~dp0"
:menu
cls
echo ====================================================
echo   ContextToolbox (FastCopy + Altare + Unlocker)
echo ====================================================
echo.
echo   1 Install / Reinstall (compile + menu + single tray)
echo   2 Install and retire old standalone trays (FastCopyHotkey / Altare)
echo   3 Open Control Center (Queue / Cloud / Undo / Unlocker)
echo   4 Restart tray daemon
echo   5 Uninstall (keep settings and keys)
echo   6 Complete uninstall (delete cache and history, keep D:\ keys)
echo   7 Restart Explorer (refresh context menu)
echo   8 Uninstall legacy FastCopyLite ONLY (clean old menu and startup)
echo   0 Exit
echo.
set /p choice="Select [0-8]: "
if "%choice%"=="1" goto install
if "%choice%"=="2" goto install_retire
if "%choice%"=="3" goto center
if "%choice%"=="4" goto restart_tray
if "%choice%"=="5" goto uninstall
if "%choice%"=="6" goto complete
if "%choice%"=="7" goto restart_explorer
if "%choice%"=="8" goto uninstall_legacy
if "%choice%"=="0" exit /b 0
goto menu

:install
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0fix-bom.ps1" -Quiet
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-Toolbox.ps1"
echo.
pause
goto menu

:install_retire
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0fix-bom.ps1" -Quiet
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-Toolbox.ps1" -RetireLegacyDaemons
echo.
pause
goto menu

:center
set "EXE=%LOCALAPPDATA%\ContextToolbox\bin\ContextToolbox.exe"
if not exist "%EXE%" (
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0fix-bom.ps1" -Quiet
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-Toolbox.ps1" -BuildOnly
)
if exist "%EXE%" start "" "%EXE%" --center
goto menu

:restart_tray
powershell -NoProfile -Command "Get-Process ContextToolbox -EA SilentlyContinue | Stop-Process -Force; Start-Sleep -m 300; $exe = Join-Path $env:LOCALAPPDATA 'ContextToolbox\bin\ContextToolbox.exe'; if (Test-Path $exe) { Start-Process $exe -ArgumentList '--daemon' -WindowStyle Hidden; Write-Host 'Tray daemon restarted.' } else { Write-Host 'Not installed yet.' }"
echo.
pause
goto menu

:uninstall
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0fix-bom.ps1" -Quiet
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Uninstall-Toolbox.ps1"
echo.
pause
goto menu

:complete
echo WARNING: this removes ContextToolbox cache, queue and local logs.
set /p confirm="Type YES to continue: "
if not "%confirm%"=="YES" goto menu
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0fix-bom.ps1" -Quiet
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Uninstall-Toolbox.ps1" -Complete
echo.
pause
goto menu

:restart_explorer
taskkill /f /im explorer.exe >nul 2>&1
timeout /t 2 /nobreak >nul
start explorer.exe
echo Explorer restarted.
echo.
pause
goto menu

:uninstall_legacy
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0fix-bom.ps1" -Quiet
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Uninstall-Toolbox.ps1" -LegacyFastCopyOnly
echo.
pause
goto menu
