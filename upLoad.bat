@echo off
chcp 65001 >nul
setlocal EnableDelayedExpansion

rem ============================================================
rem TabTaskExplorer quick upload: pull, normalize, commit, push.
rem Run from the repository root, or double-click this file.
rem Uses gitee/github remotes when configured, otherwise origin.
rem ASCII-only on purpose: cmd.exe batch parsing is unreliable
rem with non-ASCII text across different console code pages.
rem ============================================================

cd /d "%~dp0"
set LOCK_PATH=%~dp0.git\index.lock

where git >nul 2>&1
if errorlevel 1 (
    echo [ERROR] Git was not found. Install Git and add it to PATH.
    pause
    exit /b 1
)

rem ---------- Pull latest code ----------
set PULL_COUNT=0
for %%R in (gitee github) do (
    git remote get-url %%R >nul 2>&1
    if not errorlevel 1 (
        echo Pulling main from %%R ...
        git pull %%R main
        if errorlevel 1 (
            echo [ERROR] Pull from %%R failed. Check network, remotes, or local conflicts.
            pause
            exit /b 1
        )
        set PULL_COUNT=1
    )
)
if "!PULL_COUNT!"=="0" (
    echo No gitee/github remote found, pulling main from origin ...
    git pull origin main
    if errorlevel 1 (
        echo [ERROR] Pull from origin failed. Check network, remotes, or local conflicts.
        pause
        exit /b 1
    )
)

rem ---------- Normalize text files to UTF-8 ----------
where python >nul 2>&1
if errorlevel 1 (
    echo [WARN] Python was not found, skipping UTF-8 normalization.
) else (
    echo Normalizing text files to UTF-8 ...
    python convert_to_utf8.py
    if errorlevel 1 (
        echo [ERROR] UTF-8 normalization failed. Check Python or the converter output.
        pause
        exit /b 1
    )
)

rem ---------- Stage and commit ----------
call :RecoverIndexLock
if errorlevel 1 (
    echo [ERROR] Cannot continue: .git\index.lock check or recovery failed. See details above.
    pause
    exit /b 1
)

call :StageAll
if errorlevel 1 (
    echo [ERROR] git add failed even after index.lock recovery. Check file permissions or repository state.
    pause
    exit /b 1
)

git diff --cached --quiet
if errorlevel 1 (
    echo Committing changes ...
    git commit -m "Quick upload: latest code"
    if errorlevel 1 (
        echo [ERROR] Commit failed. Configure git user.name and user.email first.
        pause
        exit /b 1
    )
) else (
    echo No changes to commit.
)

rem ---------- Push ----------
set PUSH_COUNT=0
for %%R in (github gitee) do (
    git remote get-url %%R >nul 2>&1
    if not errorlevel 1 (
        echo Pushing main to %%R ...
        git push %%R main
        if errorlevel 1 (
            echo [ERROR] Push to %%R failed. Check network, permissions, or branch protection.
            pause
            exit /b 1
        )
        set PUSH_COUNT=1
    )
)
if "!PUSH_COUNT!"=="0" (
    echo No github/gitee remote found, pushing main to origin ...
    git push origin main
    if errorlevel 1 (
        echo [ERROR] Push to origin failed. Check network, permissions, or branch protection.
        pause
        exit /b 1
    )
)

echo Upload finished.
pause
endlocal
exit /b 0

rem ============================================================
rem Detect active git processes (git.exe and its helpers).
rem TortoiseGit cache TGitCache.exe is NOT a git operation.
rem Sets GIT_ACTIVE=1/0 and GIT_PIDS to the running process list.
rem ============================================================
:CheckGitProcess
set GIT_ACTIVE=0
set GIT_PIDS=
for /f "delims=" %%L in ('powershell -NoProfile -Command "$p=@(Get-Process -Name git,git-remote-https,git-remote-http,git-upload-pack,git-receive-pack,git-daemon -ErrorAction SilentlyContinue); if($p.Count -gt 0){($p | ForEach-Object { $_.ProcessName + '(PID=' + $_.Id + ')' }) -join ', '}" 2^>nul') do set "GIT_PIDS=%%L"
if not "!GIT_PIDS!"=="" set GIT_ACTIVE=1
exit /b 0

rem ============================================================
rem Handle .git\index.lock: only remove it when NO git process is alive.
rem If a real git process is running, refuse to delete the lock and
rem print an explicit diagnostic instead of a vague "git add failed".
rem ============================================================
:RecoverIndexLock
if not exist "!LOCK_PATH!" exit /b 0
echo [INFO] Found .git\index.lock; checking for active git processes ...
call :CheckGitProcess
if "!GIT_ACTIVE!"=="1" (
    echo [ERROR] Git is still running: !GIT_PIDS!
    echo [ERROR] .git\index.lock is therefore valid and was NOT removed.
    echo [ERROR] Wait for the git operation to finish, or close those processes, then rerun upLoad.bat.
    exit /b 1
)
echo [INFO] No git process found; .git\index.lock is stale.
del /f /q "!LOCK_PATH!" >nul 2>&1
if exist "!LOCK_PATH!" (
    echo [ERROR] No git process is running, but stale .git\index.lock could not be removed.
    echo [ERROR] Check file permissions or read-only attributes, then delete it manually and rerun upLoad.bat.
    exit /b 1
)
echo [INFO] Stale .git\index.lock removed.
exit /b 0

rem ============================================================
rem Run git add --all, capture its output, and on index.lock errors
rem recover the stale lock and retry once with clear diagnostics.
rem ============================================================
:StageAll
set GIT_ADD_LOG=%TEMP%\TabTaskExplorer-git-add.log
git add --all > "!GIT_ADD_LOG!" 2>&1
set GIT_ADD_RC=!ERRORLEVEL!
type "!GIT_ADD_LOG!"
if "!GIT_ADD_RC!"=="0" exit /b 0
set GIT_LOCK_HIT=0
findstr /I /C:"index.lock" "!GIT_ADD_LOG!" >nul 2>&1
if not errorlevel 1 set GIT_LOCK_HIT=1
if exist "!LOCK_PATH!" set GIT_LOCK_HIT=1
if "!GIT_LOCK_HIT!"=="0" (
    echo [ERROR] git add exit code=!GIT_ADD_RC! and this is not an index.lock issue.
    exit /b 1
)
echo [WARN] git add exit code=!GIT_ADD_RC! due to .git\index.lock; checking git processes ...
call :RecoverIndexLock
if errorlevel 1 exit /b 1
echo [INFO] Retrying git add --all once ...
git add --all > "!GIT_ADD_LOG!" 2>&1
set GIT_ADD_RC=!ERRORLEVEL!
type "!GIT_ADD_LOG!"
if "!GIT_ADD_RC!"=="0" (
    echo [INFO] git add succeeded after index.lock recovery.
    exit /b 0
)
echo [ERROR] git add retry failed, exit code=!GIT_ADD_RC!. Check file permissions or repository state.
exit /b 1
