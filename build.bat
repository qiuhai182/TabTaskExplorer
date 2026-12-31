@echo off
chcp 65001 >nul
setlocal

rem Always run from the folder containing this script, no matter where it is invoked from.
cd /d "%~dp0"

rem ============================================================
rem TabTaskExplorer build script
rem Usage: build.bat             self-contained single file (default, no .NET runtime required)
rem        build.bat full        same as default (kept for backward compatibility)
rem        build.bat framework   framework-dependent single file (.NET 10 runtime required)
rem Exit codes: 0 = success, 1 = failed (which step is reported at the end)
rem Note: keep this batch file pure ASCII. Windows 10 cmd.exe with chcp 65001 can
rem       mis-parse UTF-8 multibyte characters in batch lines and split a line
rem       into an invalid command. All Chinese console reporting lives in
rem       build-steps.ps1; full raw output is written to the build log.
rem ============================================================

set CONFIG=Release
set RID=win-x64
set OUTPUT=%~dp0output
set PROJECT=%~dp0src\TabTaskExplorer.App\TabTaskExplorer.App.csproj
set SELF_CONTAINED=true
set STEPS=%~dp0build-steps.ps1
set BUILD_LOG=%TEMP%\TabTaskExplorer-build.log
set FAILED_STAGE=
set FAIL_REASON=

if /i "%~1"=="full" set SELF_CONTAINED=true
if /i "%~1"=="framework" set SELF_CONTAINED=false

type nul > "%BUILD_LOG%"
for /f "tokens=1-4 delims=:.," %%a in ("%TIME%") do set "START_TIME=%%a:%%b:%%c.%%d"

rem ---------- Step 1+2+begin 3: single PowerShell process for report, encoding normalization and preflight ----------
for /f "tokens=1-4 delims=:.," %%a in ("%TIME%") do set "STAGE1_START=%%a:%%b:%%c.%%d"
powershell -NoProfile -ExecutionPolicy Bypass -File "%STEPS%" -Step prepare -Root "%~dp0." -Output "%OUTPUT%" -Log "%BUILD_LOG%" -Mode "%SELF_CONTAINED%" -Config "%CONFIG%" -Rid "%RID%" -StartClock "%START_TIME%" -Stage1Clock "%STAGE1_START%"
if errorlevel 3 (
    set "FAILED_STAGE=Preflight"
    goto FAIL
)
if errorlevel 2 (
    set "FAILED_STAGE=Preflight"
    goto FAIL
)
if errorlevel 1 (
    set "FAILED_STAGE=Encoding"
    goto FAIL
)

rem ---------- Step 3: publish ----------
for /f "tokens=1-4 delims=:.," %%a in ("%TIME%") do set "PUBLISH_START=%%a:%%b:%%c.%%d"
dotnet publish "%PROJECT%" -c %CONFIG% -r %RID% --self-contained %SELF_CONTAINED% -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true -p:DebugType=none -o "%OUTPUT%" >> "%BUILD_LOG%" 2>&1
set PUBLISH_RESULT=%errorlevel%
for /f "tokens=1-4 delims=:.," %%a in ("%TIME%") do set "PUBLISH_END=%%a:%%b:%%c.%%d"

if not "%PUBLISH_RESULT%"=="0" goto PUBLISH_FAILED

rem Remove native debug symbols so the output folder only contains the single exe
del "%OUTPUT%\*.pdb" 2>nul

powershell -NoProfile -ExecutionPolicy Bypass -File "%STEPS%" -Step publish-ok -Output "%OUTPUT%" -Log "%BUILD_LOG%" -StartClock "%START_TIME%" -StageClock "%PUBLISH_START%" -PublishStart "%PUBLISH_START%" -PublishEnd "%PUBLISH_END%" -ExitCode 0
pause
endlocal
exit /b 0

:PUBLISH_FAILED
powershell -NoProfile -ExecutionPolicy Bypass -File "%STEPS%" -Step publish-fail -Output "%OUTPUT%" -Log "%BUILD_LOG%" -StartClock "%START_TIME%" -StageClock "%PUBLISH_START%" -PublishStart "%PUBLISH_START%" -PublishEnd "%PUBLISH_END%" -ExitCode %PUBLISH_RESULT%
pause
endlocal
exit /b 1

:FAIL
powershell -NoProfile -ExecutionPolicy Bypass -File "%STEPS%" -Step stage-fail -Stage "%FAILED_STAGE%" -Log "%BUILD_LOG%" -StartClock "%START_TIME%"
pause
endlocal
exit /b 1
