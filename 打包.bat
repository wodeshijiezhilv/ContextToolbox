@echo off
cd /d "%~dp0"
echo ============================================
echo   ContextToolbox Setup Builder
echo ============================================
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0fix-bom.ps1" -Quiet
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Build-Setup.ps1"
echo.
pause
