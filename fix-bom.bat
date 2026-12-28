@echo off
cd /d "%~dp0"
echo ============================================
echo   ContextToolbox BOM / CRLF Check and Fix
echo ============================================
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0fix-bom.ps1"
echo.
pause
