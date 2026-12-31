@echo off
rem Asks for administrator rights, then runs the update script next to this file
fltmc >nul 2>&1
if errorlevel 1 (
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Update-Jellyfin.ps1"
echo.
pause
