@echo off
setlocal

set /p "inf2catPath=Please enter the full path to the inf2cat.exe file (defaults to C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x86\inf2cat.exe): "
if "%inf2catPath%"=="" set "inf2catPath=C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x86\inf2cat.exe"
if not exist "%inf2catPath%" exit /b 1

set /p "isccPath=Please enter the full path to the Inno Setup ISCC.exe file (defaults to C:\Program Files (x86)\Inno Setup 6\ISCC.exe): "
if "%isccPath%"=="" set "isccPath=C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
if not exist "%isccPath%" exit /b 1

set /p "win10SourceDir=Please enter the directory containing Win10 AMD64\AmtPtpDevice.inf and MagicTrackpad2ForWindows.cer (defaults to .\MT2FW10-amd64-SelfSigned): "
if "%win10SourceDir%"=="" set "win10SourceDir=.\MT2FW10-amd64-SelfSigned"
if not exist "%win10SourceDir%\AMD64\AmtPtpDevice.inf" exit /b 1
if not exist "%win10SourceDir%\MagicTrackpad2ForWindows.cer" exit /b 1

set /p "driverBinDir=Please enter the directory containing signed AMD64 AmtPtpDeviceUsbUm.dll and AmtPtpHidFilter.sys (defaults to .\MT2FW11-MSSigned\AMD64): "
if "%driverBinDir%"=="" set "driverBinDir=.\MT2FW11-MSSigned\AMD64"
if not exist "%driverBinDir%\AmtPtpDeviceUsbUm.dll" exit /b 1
if not exist "%driverBinDir%\AmtPtpHidFilter.sys" exit /b 1

set /p "sha1TpDr=Please enter the SHA1 Thumbprint for signing the driver package: "
set /p "sha1TpCp=Please enter the SHA1 Thumbprint for signing the Control Panel and installer (defaults to driver thumbprint): "
if "%sha1TpCp%"=="" set "sha1TpCp=%sha1TpDr%"

dotnet publish ..\AmtPtpControlPanel.WinUI3\AmtPtpControlPanel.WinUI3.csproj -c Release -p:PublishProfile=win-x64
if %errorlevel% neq 0 exit /b %errorlevel%

if exist result rmdir result /S /Q
mkdir result
mkdir result\AMD64

copy "%win10SourceDir%\AMD64\AmtPtpDevice.inf" result\AMD64
if %errorlevel% neq 0 exit /b %errorlevel%
copy ..\AmtPtpControlPanel.WinUI3\bin\publish\win-x64\AmtPtpControlPanel.WinUI3.exe result\AmtPtpControlPanel.WinUI3-amd64.exe
if %errorlevel% neq 0 exit /b %errorlevel%
copy "%win10SourceDir%\MagicTrackpad2ForWindows.cer" result
if %errorlevel% neq 0 exit /b %errorlevel%
copy "%driverBinDir%\AmtPtpDeviceUsbUm.dll" result\AMD64
if %errorlevel% neq 0 exit /b %errorlevel%
copy "%driverBinDir%\AmtPtpHidFilter.sys" result\AMD64
if %errorlevel% neq 0 exit /b %errorlevel%

signtool sign /v /fd sha256 /sha1 "%sha1TpCp%" /t http://timestamp.digicert.com result\AmtPtpControlPanel.WinUI3-amd64.exe
if %errorlevel% neq 0 exit /b %errorlevel%

"%inf2catPath%" /driver:result\AMD64 /os:10_X64
if %errorlevel% neq 0 exit /b %errorlevel%

signtool sign /v /fd sha256 /sha1 "%sha1TpDr%" /t http://timestamp.digicert.com result\AMD64\AmtPtpDevice.cat
if %errorlevel% neq 0 exit /b %errorlevel%

"%isccPath%" /DSourceDir=result /DOutputDir=result /DOutputBaseFilename=MagicTrackpad2ForWindows-Win10-AMD64-Setup /DIncludeArm64=0 MagicTrackpad2ForWindows.iss
if %errorlevel% neq 0 exit /b %errorlevel%

signtool sign /v /fd sha256 /sha1 "%sha1TpCp%" /t http://timestamp.digicert.com result\MagicTrackpad2ForWindows-Win10-AMD64-Setup.exe
if %errorlevel% neq 0 exit /b %errorlevel%

echo ---------
echo Success!
echo ---------
exit /b 0

endlocal
