@echo off
rem ==========================================================================
rem  EVA Pulse - development launcher
rem  Every network has a heartbeat.
rem
rem  Starts the existing Release build of the WPF application (EvaPulse.exe).
rem  No restore, no build, no tests, no elevation. Run Build-EVA-Pulse.bat first.
rem  Development convenience only - this is not the portable package (Phase 7).
rem ==========================================================================
setlocal EnableExtensions

rem Paths relative to this file; quoted everywhere (spaces and parentheses are fine).
set "ROOT=%~dp0"
set "APPDIR="
for %%D in (
    "%ROOT%src\EvaPulse.App\bin\Release\net10.0-windows"
    "%ROOT%src\EvaPulse.App\bin\x64\Release\net10.0-windows"
) do (
    if not defined APPDIR if exist "%%~D\EvaPulse.exe" set "APPDIR=%%~D"
)

if not defined APPDIR goto :nobuild

rem The MAC vendor database is read from the MacVendors folder next to EvaPulse.exe
rem (or downloaded there on first run; see docs\WINDOWS_VALIDATION.md).
start "" /D "%APPDIR%" "%APPDIR%\EvaPulse.exe"
if errorlevel 1 goto :startfailed
exit /b 0

:nobuild
echo.
echo   EVA Pulse - no Release build found.
echo.
echo   Expected: src\EvaPulse.App\bin\Release\net10.0-windows\EvaPulse.exe
echo   Run Build-EVA-Pulse.bat first (it restores, builds in Release and runs the tests),
echo   then double-click Launch-EVA-Pulse.bat again.
echo.
pause
exit /b 1

:startfailed
echo.
echo   EVA Pulse could not be started from:
echo   "%APPDIR%\EvaPulse.exe"
echo.
pause
exit /b 1
