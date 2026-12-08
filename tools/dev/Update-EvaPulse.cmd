@echo off
rem Double-click: updates EVA Pulse from the newest green GitHub build (see Update-EvaPulse.ps1). Optional: a branch name.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Update-EvaPulse.ps1" %*
echo.
pause
