@echo off
setlocal EnableDelayedExpansion
cd /d "%~dp0"
set LOCK_PATH=%~dp0.git\index.lock
call upLoad.bat :RecoverIndexLock
echo SUB_RC=!ERRORLEVEL!
if exist "!LOCK_PATH!" (echo LOCK_KEPT) else (echo LOCK_REMOVED)
