@echo off
setlocal

set /p "inf2catPath=Please enter the full path to the inf2cat.exe file (defaults to C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x86\inf2cat.exe): "
if "%inf2catPath%"=="" set "inf2catPath=C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x86\inf2cat.exe"
if not exist "%inf2catPath%" exit /b 1

set /p "sha1TpDr=Please enter the SHA1 Thumbprint for signing the driver package: "
set /p "sha1TpInstaller=Please enter the SHA1 Thumbprint for signing the installer exe (leave blank to reuse driver thumbprint): "
if "%sha1TpInstaller%"=="" set "sha1TpInstaller=%sha1TpDr%"

rmdir result /S /Q
mkdir result
mkdir result\AMD64

copy .\MT2FW10-amd64-20260318-SelfSigned\AMD64\AmtPtpDevice.inf result\AMD64 & REM old inf; change only DriverVer
if %errorlevel% neq 0 exit /b %errorlevel%

set "CP_EXE_NAME=AmtPtpControlPanel.WinUI3.exe"
if exist ".\MT2FW11-20260930-MSSigned\AmtPtpControlPanel.WinUI3-amd64.exe" (
    copy .\MT2FW11-20260930-MSSigned\AmtPtpControlPanel.WinUI3-amd64.exe result\AmtPtpControlPanel.WinUI3.exe
    if errorlevel 1 exit /b 1
) else if exist "..\AmtPtpControlPanel.WinUI3\bin\publish\win-x64\AmtPtpControlPanel.WinUI3.exe" (
    copy ..\AmtPtpControlPanel.WinUI3\bin\publish\win-x64\AmtPtpControlPanel.WinUI3.exe result\AmtPtpControlPanel.WinUI3.exe
    if errorlevel 1 exit /b 1
) else (
    set "CP_EXE_NAME=AmtPtpControlPanel.exe"
    copy .\MT2FW11-20260930-MSSigned\AmtPtpControlPanel.exe result
    if errorlevel 1 exit /b 1
)

copy .\MT2FW10-amd64-20260318-SelfSigned\MagicTrackpad2ForWindows.cer result
if %errorlevel% neq 0 exit /b %errorlevel%
copy .\MT2FW11-20260930-MSSigned\AMD64\AmtPtpDeviceUsbUm.dll result\AMD64
if %errorlevel% neq 0 exit /b %errorlevel%
copy .\MT2FW11-20260930-MSSigned\AMD64\AmtPtpHidFilter.sys result\AMD64
if %errorlevel% neq 0 exit /b %errorlevel%

"%inf2catPath%" /driver:result\AMD64 /os:10_X64
if %errorlevel% neq 0 exit /b %errorlevel%

signtool sign /v /fd sha256 /sha1 "%sha1TpDr%" /t http://timestamp.digicert.com result\AMD64\AmtPtpDevice.cat
if %errorlevel% neq 0 exit /b %errorlevel%

set "INCLUDE_ARM64=0"
set "AMD64_DRIVER_DIR=%cd%\result\AMD64"
set "AMD64_CONTROL_PANEL=%cd%\result\%CP_EXE_NAME%"
set "CONTROL_PANEL_NAME=%CP_EXE_NAME%"
set "WIN10_CERT_FILE=%cd%\result\MagicTrackpad2ForWindows.cer"
set "OUTPUT_DIR=%cd%\result"
set "OUTPUT_BASENAME=MagicTrackpad2ForWindows-Win10-AMD64-Setup"
set "SIGN_SHA1=%sha1TpInstaller%"
call ..\installer\build_installer.bat
if %errorlevel% neq 0 exit /b %errorlevel%

echo ---------
echo Success!
echo ---------
exit /b 0

endlocal
