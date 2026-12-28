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
rem       into an invalid command (for example "code normalization" text).
rem ============================================================

set CONFIG=Release
set RID=win-x64
set OUTPUT=%~dp0output
set PROJECT=%~dp0src\TabTaskExplorer.App\TabTaskExplorer.App.csproj
set SELF_CONTAINED=true
set BUILD_LOG=%TEMP%\TabTaskExplorer-build.log
set FAILED_STAGE=
set FAIL_REASON=

if /i "%~1"=="full" set SELF_CONTAINED=true
if /i "%~1"=="framework" set SELF_CONTAINED=false

echo ============================================================
echo TabTaskExplorer build started
echo ============================================================
if /i "%SELF_CONTAINED%"=="true" (
    echo Mode: self-contained single file ^(no .NET runtime required^)
) else (
    echo Mode: framework-dependent single file ^(.NET 10 runtime required^)
)

rem ---------- Step 0: normalize source encoding to UTF-8 BOM ----------
rem Locked or unreadable files are skipped with a warning; only U+FFFD
rem replacement characters in source files fail the build.
echo [1/3] Normalizing source encoding to UTF-8 BOM ...
powershell -NoProfile -ExecutionPolicy Bypass -Command "$utf8Bom = New-Object System.Text.UTF8Encoding($true); $utf8NoBom = New-Object System.Text.UTF8Encoding($false); $utf8Strict = New-Object System.Text.UTF8Encoding($false, $true); $gbk = [System.Text.Encoding]::GetEncoding(936); $root = '%~dp0'; $codeFiles = Get-ChildItem (Join-Path $root 'src') -Recurse -File -Include *.cs,*.axaml,*.csproj,*.props,*.md,*.json,*.editorconfig; $done = 0; $skippedCount = 0; $skippedText = ''; $brokenCount = 0; $brokenText = ''; foreach ($file in $codeFiles) { try { $bytes = [System.IO.File]::ReadAllBytes($file.FullName); if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) { $text = $utf8Strict.GetString($bytes[3..($bytes.Length-1)]) } else { try { $text = $utf8Strict.GetString($bytes) } catch { $text = $gbk.GetString($bytes) } }; while ($text.Length -gt 0 -and $text[0] -eq [char]0xFEFF) { $text = $text.Substring(1) }; if ($text.StartsWith('?<') -or $text.StartsWith('?using')) { $text = $text.Substring(1) }; [System.IO.File]::WriteAllText($file.FullName, $text, $utf8Bom); $done = $done + 1 } catch { $skippedCount = $skippedCount + 1; $skippedText = $skippedText + 'WARNING: encoding normalization skipped locked or unreadable file: ' + $file.FullName + [Environment]::NewLine } }; $scripts = 'build.bat,upLoad.sh,start.bat,stop.bat,restart.bat'.Split(',') | ForEach-Object { Join-Path $root $_ } | Where-Object { Test-Path $_ }; foreach ($file in $scripts) { try { $bytes = [System.IO.File]::ReadAllBytes($file); if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) { $text = $utf8Strict.GetString($bytes[3..($bytes.Length-1)]) } else { try { $text = $utf8Strict.GetString($bytes) } catch { $text = $gbk.GetString($bytes) } }; [System.IO.File]::WriteAllText($file, $text, $utf8NoBom) } catch { $skippedCount = $skippedCount + 1; $skippedText = $skippedText + 'WARNING: encoding normalization skipped locked or unreadable file: ' + $file + [Environment]::NewLine } }; foreach ($file in $codeFiles) { try { $txt = [System.IO.File]::ReadAllText($file.FullName, $utf8Strict); if ($txt.Contains([string][char]0xFFFD)) { $brokenCount = $brokenCount + 1; $brokenText = $brokenText + 'ENCODING-BROKEN: ' + $file.FullName + [Environment]::NewLine } } catch { } }; if ($skippedCount -gt 0) { Write-Host $skippedText; Write-Host ('WARNING: encoding normalization skipped ' + $skippedCount + ' file(s) (locked or unreadable); build continues') }; if ($brokenCount -gt 0) { Write-Host $brokenText; Write-Host ('Source encoding corrupted: ' + $brokenCount + ' file(s) contain U+FFFD; build aborted'); exit 1 }; Write-Host ('Step 0 encoding normalization complete: processed ' + $done + ' file(s), skipped ' + $skippedCount); exit 0"
if errorlevel 1 (
    set "FAILED_STAGE=Encoding"
    set "FAIL_REASON=Source files contain U+FFFD replacement characters; fix them before building"
    goto FAIL
)

rem ---------- Preflight: make sure the app is not running and the output exe is not locked ----------
echo [2/3] Checking output target lock ...
powershell -NoProfile -ExecutionPolicy Bypass -Command "$target = '%OUTPUT%\TabTaskExplorer.exe'; $procs = @(Get-Process -Name TabTaskExplorer -ErrorAction SilentlyContinue); if ($procs.Count -gt 0) { Write-Host ('ERROR: TabTaskExplorer.exe is running (PID=' + (($procs | ForEach-Object { $_.Id }) -join ',') + '); exit it (or run stop.bat) before building.'); exit 2 }; if (-not (Test-Path $target)) { exit 0 }; try { $stream = [System.IO.File]::Open($target, 'Open', 'ReadWrite', 'None'); $stream.Close(); exit 0 } catch { Write-Host ('ERROR: TabTaskExplorer.exe is running or output file is locked: ' + $target); exit 1 }"
if errorlevel 2 (
    set "FAILED_STAGE=Preflight"
    set "FAIL_REASON=TabTaskExplorer.exe is running; exit it (or run stop.bat) before building"
    goto FAIL
)
if errorlevel 1 (
    set "FAILED_STAGE=Preflight"
    set "FAIL_REASON=TabTaskExplorer.exe is running or output file is locked: %OUTPUT%\TabTaskExplorer.exe"
    goto FAIL
)

rem ---------- Step 3: publish ----------
echo [3/3] Publishing to %OUTPUT% ...
echo Build log: %BUILD_LOG%
dotnet publish "%PROJECT%" -c %CONFIG% -r %RID% --self-contained %SELF_CONTAINED% -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true -p:DebugType=none -o "%OUTPUT%" > "%BUILD_LOG%" 2>&1
set PUBLISH_RESULT=%errorlevel%
type "%BUILD_LOG%"

if not "%PUBLISH_RESULT%"=="0" goto PUBLISH_FAILED

rem Remove native debug symbols so the output folder only contains the single exe
del "%OUTPUT%\*.pdb" 2>nul

echo.
powershell -NoProfile -ExecutionPolicy Bypass -Command "$f = Get-Item -LiteralPath '%OUTPUT%\TabTaskExplorer.exe'; Write-Host ('Artifact timestamp: ' + $f.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss') + '  size=' + $f.Length + ' bytes')"
echo BUILD OK: %OUTPUT%\TabTaskExplorer.exe
echo Build result: success (exit code 0)
echo Full build log: %BUILD_LOG%
echo ============================================================
pause
endlocal
exit /b 0

:PUBLISH_FAILED
findstr /C:"error NU" "%BUILD_LOG%" >nul
if not errorlevel 1 goto FAILED_RESTORE
findstr /C:": error CS" "%BUILD_LOG%" >nul
if not errorlevel 1 goto FAILED_COMPILE
findstr /C:"error AVLN" "%BUILD_LOG%" >nul
if not errorlevel 1 goto FAILED_COMPILE
findstr /C:"UnauthorizedAccessException" "%BUILD_LOG%" >nul
if not errorlevel 1 goto FAILED_LOCKED
findstr /C:"being used by another process" "%BUILD_LOG%" >nul
if not errorlevel 1 goto FAILED_LOCKED
findstr /C:"error MSB" "%BUILD_LOG%" >nul
if not errorlevel 1 goto FAILED_MSBUILD
set "FAILED_STAGE=Publish"
set "FAIL_REASON=Publish step failed; see log above"
goto FAIL_DETAIL

:FAILED_RESTORE
set "FAILED_STAGE=Restore"
set "FAIL_REASON=NuGet package restore failed; check package sources and network"
goto FAIL_DETAIL

:FAILED_COMPILE
set "FAILED_STAGE=Compile"
set "FAIL_REASON=C#/XAML compile error; fix before rebuilding"
goto FAIL_DETAIL

:FAILED_LOCKED
set "FAILED_STAGE=Publish"
set "FAIL_REASON=TabTaskExplorer.exe is running or output file is locked"
goto FAIL_DETAIL

:FAILED_MSBUILD
set "FAILED_STAGE=Publish"
set "FAIL_REASON=MSBuild task failed; see log above"
goto FAIL_DETAIL

:FAIL_DETAIL
echo ------------------ Error details ------------------
findstr /R /C:": error " /C:"error NU" /C:"error MSB" /C:"error AVLN" "%BUILD_LOG%"
goto FAIL

:FAIL
echo.
echo ================== BUILD FAILED ==================
echo Failed stage: %FAILED_STAGE%
echo Reason: %FAIL_REASON%
echo Full build log: %BUILD_LOG%
echo ==============================================
echo Build result: failed (exit code 1)
pause
endlocal
exit /b 1
