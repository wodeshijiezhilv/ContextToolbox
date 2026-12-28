@echo off
cd /d "%~dp0"
:menu
cls
echo ====================================================
echo   ContextToolbox / Legacy Menus Uninstaller
echo ====================================================
echo.
echo   1 Uninstall ContextToolbox (keep settings and history)
echo   2 Uninstall legacy standalone tools ONLY (FastCopyLite / AltareVideoShare / ProjectAIPacker)
echo   3 Uninstall BOTH ContextToolbox and legacy standalone tools
echo   4 Complete uninstall (delete cache, logs and all legacy menus, keep D:\ keys)
echo   0 Cancel
echo.
set /p choice="Select [0-4]: "
if "%choice%"=="1" goto un_tb
if "%choice%"=="2" goto un_legacy
if "%choice%"=="3" goto un_both
if "%choice%"=="4" goto un_complete
if "%choice%"=="0" exit /b 0
goto menu

:un_tb
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0fix-bom.ps1" -Quiet
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Uninstall-Toolbox.ps1"
echo.
pause
exit /b 0

:un_legacy
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0fix-bom.ps1" -Quiet
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Uninstall-Toolbox.ps1" -LegacyOnly
echo.
pause
exit /b 0

:un_both
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0fix-bom.ps1" -Quiet
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Uninstall-Toolbox.ps1" -UninstallLegacy
echo.
pause
exit /b 0

:un_complete
echo WARNING: this removes ContextToolbox cache, queue, legacy FastCopyLite/AltareVideoShare and local logs.
set /p confirm="Type YES to continue: "
if not "%confirm%"=="YES" goto menu
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0fix-bom.ps1" -Quiet
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Uninstall-Toolbox.ps1" -Complete
echo.
pause
exit /b 0
