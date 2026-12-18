@echo off
rem ==========================================================================
rem  EVA Pulse - one-click restore, build and test
rem  Every network has a heartbeat.
rem
rem  Usage:  double-click, or  Build-EVA-Pulse.bat [Debug|Release]
rem  Steps:  check SDK -> restore -> build -> test (one TRX per test project in TestResults\)
rem  Changes nothing outside this folder.
rem  Colours: cyan = EVA Pulse branding, green = success, red = failure.
rem ==========================================================================
setlocal EnableExtensions
cd /d "%~dp0"

rem ANSI escape character (VT sequences are supported by the Windows 10/11 console).
for /f %%e in ('echo prompt $E ^| cmd') do set "ESC=%%e"
set "CYAN=%ESC%[96m"
set "TEAL=%ESC%[36m"
set "GREEN=%ESC%[92m"
set "RED=%ESC%[91m"
set "AMBER=%ESC%[93m"
set "RESET=%ESC%[0m"

set "CONFIG=%~1"
if "%CONFIG%"=="" set "CONFIG=Release"

echo.
echo %CYAN%  ==============================================================%RESET%
echo %CYAN%     E V A   P U L S E        ___/\  /\___________________%RESET%
echo %CYAN%     Network Monitoring Tools     \/%RESET%
echo %CYAN%  ==============================================================%RESET%
echo.
echo %TEAL%  Every network has a heartbeat.   -/\/\-   Powered by Clearcomputing%RESET%
echo.
echo %CYAN%  Build and test - configuration: %CONFIG%%RESET%
echo %TEAL%  -------------------------------------------------------------%RESET%
echo.

where dotnet >nul 2>&1
if errorlevel 1 (
    echo %RED%[FAIL] dotnet not found. Install: winget install Microsoft.DotNet.SDK.10%RESET%
    goto :fail
)

set "SDKVER="
for /f "delims=" %%v in ('dotnet --version 2^>nul') do set "SDKVER=%%v"
if not defined SDKVER (
    echo %RED%[FAIL] No .NET SDK matches global.json. Install the .NET 10 SDK.%RESET%
    goto :fail
)
echo %CYAN%[INFO]%RESET% .NET SDK %SDKVER%

echo.
echo %CYAN%[1/3] Restore...%RESET%
dotnet restore EvaPulse.sln --nologo
if errorlevel 1 goto :fail

echo.
echo %CYAN%[2/3] Build (%CONFIG%)...%RESET%
dotnet build EvaPulse.sln -c %CONFIG% --no-restore --nologo
if errorlevel 1 goto :fail

echo.
echo %CYAN%[3/3] Tests...%RESET%
rem One TRX file per test project, with distinct names (no collision / overwrite).
set "TESTFAILED="
for %%P in (EvaPulse.Core.Tests EvaPulse.Platform.Windows.Tests EvaPulse.Presentation.Tests EvaPulse.Storage.Tests) do (
    echo %TEAL%  - %%P%RESET%
    dotnet test "tests\%%P\%%P.csproj" -c %CONFIG% --no-build --nologo --logger "console;verbosity=normal" --logger "trx;LogFileName=%%P.trx" --results-directory "%~dp0TestResults"
    if errorlevel 1 set "TESTFAILED=1"
)
if defined TESTFAILED goto :fail

echo.
echo %GREEN%  ==============================================================%RESET%
echo %GREEN%   SUCCESS - restore, build and all tests passed.%RESET%
echo %GREEN%  ==============================================================%RESET%
echo %TEAL%   Test reports: TestResults\EvaPulse.Core.Tests.trx, EvaPulse.Platform.Windows.Tests.trx, EvaPulse.Presentation.Tests.trx, EvaPulse.Storage.Tests.trx%RESET%
echo %TEAL%   Launch the application: dotnet run --project src\EvaPulse.App -c %CONFIG%%RESET%
echo %TEAL%   Real-network smoke test: dotnet run --project src\EvaPulse.SmokeTest -c %CONFIG% -- --list%RESET%
echo.
if "%~1"=="" pause
exit /b 0

:fail
echo.
echo %RED%  ==============================================================%RESET%
echo %RED%   FAILED - see the messages above.%RESET%
echo %RED%  ==============================================================%RESET%
echo.
if "%~1"=="" pause
exit /b 1
