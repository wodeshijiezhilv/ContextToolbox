@echo off
set "EXE=%LOCALAPPDATA%\ContextToolbox\bin\ContextToolbox.exe"
if not exist "%EXE%" (
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-Toolbox.ps1" -BuildOnly
)
if exist "%EXE%" (
    start "" "%EXE%" --center
) else (
    echo Build failed.
    pause
)
