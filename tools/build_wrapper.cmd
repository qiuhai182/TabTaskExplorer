@echo off
setlocal

rem Build entry for the vcxproj wrapper. Actual compilation is done by dotnet CLI.
rem Usage: build_wrapper.cmd [Debug|Release] [build|rebuild|clean]
rem Called by Visual Studio 2013 NMake build/debug (F5 builds first, then starts the exe).

set "CONFIG=%~1"
if /i "%CONFIG%"=="" set "CONFIG=Debug"
set "ACTION=%~2"
if /i "%ACTION%"=="" set "ACTION=build"

for %%i in ("%~dp0..") do set "ROOT=%%~fi"
set "PROJECT=%ROOT%\src\TabTaskExplorer.App\TabTaskExplorer.App.csproj"

rem Make sure the console/output window can display UTF-8 build messages from dotnet.
chcp 65001 >nul 2>nul

rem Locate dotnet CLI even when Visual Studio was started with a minimal PATH.
set "DOTNET=dotnet"
where dotnet >nul 2>nul
if not errorlevel 1 goto :dotnet_ready
set "DOTNET="
if exist "%ProgramFiles%\dotnet\dotnet.exe" set "DOTNET=%ProgramFiles%\dotnet\dotnet.exe"
if not defined DOTNET if exist "%ProgramFiles(x86)%\dotnet\dotnet.exe" set "DOTNET=%ProgramFiles(x86)%\dotnet\dotnet.exe"
if not defined DOTNET if exist "%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe" set "DOTNET=%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe"
if not defined DOTNET (
    echo [TabTaskExplorer] ERROR: dotnet CLI was not found.
    echo Install the .NET 10 SDK and make sure "dotnet" is on PATH, then retry the build.
    exit /b 9009
)
:dotnet_ready

echo ============================================================
echo TabTaskExplorer wrapper: config=%CONFIG% action=%ACTION%
echo dotnet: %DOTNET%
echo project: %PROJECT%
echo ============================================================

if /i "%ACTION%"=="clean" goto :do_clean
if /i "%ACTION%"=="rebuild" goto :do_rebuild
"%DOTNET%" build "%PROJECT%" -c "%CONFIG%" --nologo -v:m
goto :done

:do_rebuild
"%DOTNET%" build "%PROJECT%" -c "%CONFIG%" --nologo -v:m -t:Rebuild
goto :done

:do_clean
"%DOTNET%" clean "%PROJECT%" -c "%CONFIG%" --nologo -v:m
goto :done

:done
set RESULT=%errorlevel%
if not "%RESULT%"=="0" (
    echo.
    echo [TabTaskExplorer] BUILD FAILED. Exit code=%RESULT%. See compiler errors above.
) else (
    echo.
    echo [TabTaskExplorer] BUILD SUCCEEDED.
)
exit /b %RESULT%
