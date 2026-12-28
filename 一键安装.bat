@echo off
cd /d "%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0fix-bom.ps1" -Quiet
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-Toolbox.ps1"
echo.
pause
