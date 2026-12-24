@echo off
cd /d "%~dp0"
if not exist "%~dp0app\build.ps1" goto notsource
if not exist "%~dp0app\package.json" goto notsource

rem The source is kept and the app goes in the "release" folder. "Build.bat clean" removes the source after building.
set "KEEP=-Keep"
if /i "%~1"=="clean" set "KEEP="

powershell -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "%~dp0app\build.ps1" %KEEP%
exit /b %errorlevel%

:notsource
echo.
echo   Build.bat must sit next to the "app" folder.
echo   Nothing was changed.
echo.
pause
exit /b 1
