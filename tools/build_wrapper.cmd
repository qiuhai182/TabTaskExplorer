@echo off
setlocal

rem Build entry for the vcxproj wrapper. Actual compilation is done by dotnet CLI.
rem Usage: build_wrapper.cmd [Debug|Release] [build|rebuild|clean]

set "CONFIG=%~1"
if /i "%CONFIG%"=="" set "CONFIG=Debug"
set "ACTION=%~2"
if /i "%ACTION%"=="" set "ACTION=build"

for %%i in ("%~dp0..") do set "ROOT=%%~fi"
set "PROJECT=%ROOT%\src\TabTaskExplorer.App\TabTaskExplorer.App.csproj"

echo ============================================================
echo TabTaskExplorer project wrapper: config=%CONFIG% action=%ACTION%
echo Real project: %PROJECT%
echo ============================================================

if /i "%ACTION%"=="clean" (
    dotnet clean "%PROJECT%" -c "%CONFIG%" --nologo
) else (
    if /i "%ACTION%"=="rebuild" (
        dotnet build "%PROJECT%" -c "%CONFIG%" --nologo -t:Rebuild
    ) else (
        dotnet build "%PROJECT%" -c "%CONFIG%" --nologo
    )
)

set RESULT=%errorlevel%
if not "%RESULT%"=="0" echo Project wrapper build failed. Exit code=%RESULT%
exit /b %RESULT%
