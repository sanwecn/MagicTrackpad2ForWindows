@echo off
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" -Win10 %*
set "exitCode=%errorlevel%"
endlocal & exit /b %exitCode%
