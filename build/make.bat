@echo off
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" -Sign %*
set "exitCode=%errorlevel%"
endlocal & exit /b %exitCode%
