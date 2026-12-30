@echo off
setlocal enabledelayedexpansion

REM ============================================================================
REM build_installer.bat
REM Compiles the Inno Setup 6 unified (or Windows 10 AMD64) installer and
REM optionally signs the installer executable with signtool.
REM
REM Supported environment variables (all optional with sensible defaults):
REM   ISCC_PATH           - Full path to Inno Setup 6 ISCC.exe
REM   APP_VERSION         - 4-part version (default: extracted from AmtPtpDevice_AMD64.inf)
REM   AMD64_DRIVER_DIR    - Directory containing AMD64 AmtPtpDevice.inf + binaries
REM   ARM64_DRIVER_DIR    - Directory containing ARM64 AmtPtpDevice.inf + binaries
REM   AMD64_CONTROL_PANEL - Path to AMD64 Control Panel EXE
REM   ARM64_CONTROL_PANEL - Path to ARM64 Control Panel EXE
REM   CONTROL_PANEL_NAME  - Installed Control Panel EXE filename (default: AmtPtpControlPanel.WinUI3.exe)
REM   INCLUDE_ARM64       - 1 for unified AMD64+ARM64 installer, 0 for AMD64-only (default: 1)
REM   WIN10_CERT_FILE     - Optional path to MagicTrackpad2ForWindows.cer (Windows 10 AMD64)
REM   OUTPUT_DIR          - Output directory for installer EXE (default: ..\build\result)
REM   OUTPUT_BASENAME     - Output filename without .exe (default: MagicTrackpad2ForWindows-Setup)
REM   SIGN_SHA1           - Optional SHA1 certificate thumbprint for signtool signing
REM   SIGN_TIMESTAMP_URL  - Timestamp server URL (default: http://timestamp.digicert.com)
REM ============================================================================

set "SCRIPT_DIR=%~dp0"
set "REPO_ROOT=%SCRIPT_DIR%.."

if "%ISCC_PATH%"=="" (
    if exist "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" (
        set "ISCC_PATH=C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
    ) else if exist "C:\Program Files\Inno Setup 6\ISCC.exe" (
        set "ISCC_PATH=C:\Program Files\Inno Setup 6\ISCC.exe"
    ) else (
        for /f "delims=" %%I in ('where iscc.exe 2^>nul') do set "ISCC_PATH=%%I"
    )
)

if not exist "%ISCC_PATH%" (
    echo ERROR: Inno Setup 6 compiler ^(ISCC.exe^) not found.
    echo Install Inno Setup 6 or set ISCC_PATH to the full path of ISCC.exe.
    exit /b 1
)

if "%APP_VERSION%"=="" (
    for /f "tokens=2 delims=," %%V in ('findstr /i /b "DriverVer" "%REPO_ROOT%\build\AmtPtpDevice_AMD64.inf"') do (
        set "APP_VERSION=%%V"
    )
    set "APP_VERSION=!APP_VERSION: =!"
)
if "%APP_VERSION%"=="" set "APP_VERSION=2026.3983.1.1000"

if "%AMD64_DRIVER_DIR%"=="" set "AMD64_DRIVER_DIR=%REPO_ROOT%\build\result\AMD64"
if "%ARM64_DRIVER_DIR%"=="" set "ARM64_DRIVER_DIR=%REPO_ROOT%\build\result\ARM64"
if "%AMD64_CONTROL_PANEL%"=="" set "AMD64_CONTROL_PANEL=%REPO_ROOT%\AmtPtpControlPanel.WinUI3\bin\publish\win-x64\AmtPtpControlPanel.WinUI3.exe"
if "%ARM64_CONTROL_PANEL%"=="" set "ARM64_CONTROL_PANEL=%REPO_ROOT%\AmtPtpControlPanel.WinUI3\bin\publish\win-arm64\AmtPtpControlPanel.WinUI3.exe"
if "%CONTROL_PANEL_NAME%"=="" set "CONTROL_PANEL_NAME=AmtPtpControlPanel.WinUI3.exe"
if "%INCLUDE_ARM64%"=="" set "INCLUDE_ARM64=1"
if "%OUTPUT_DIR%"=="" set "OUTPUT_DIR=%REPO_ROOT%\build\result"
if "%OUTPUT_BASENAME%"=="" set "OUTPUT_BASENAME=MagicTrackpad2ForWindows-Setup"
if "%SIGN_TIMESTAMP_URL%"=="" set "SIGN_TIMESTAMP_URL=http://timestamp.digicert.com"

set "WIN10_CERT_ARG="
if not "%WIN10_CERT_FILE%"=="" set WIN10_CERT_ARG="/DWin10CertFile=%WIN10_CERT_FILE%"

if not "%SIGN_SHA1%"=="" (
    echo Building and signing installer with SHA1 thumbprint %SIGN_SHA1%...
    "%ISCC_PATH%" ^
        "/DAppVersion=%APP_VERSION%" ^
        "/DAmd64DriverDir=%AMD64_DRIVER_DIR%" ^
        "/DArm64DriverDir=%ARM64_DRIVER_DIR%" ^
        "/DAmd64ControlPanel=%AMD64_CONTROL_PANEL%" ^
        "/DArm64ControlPanel=%ARM64_CONTROL_PANEL%" ^
        "/DControlPanelExeName=%CONTROL_PANEL_NAME%" ^
        "/DIncludeArm64=%INCLUDE_ARM64%" ^
        "/DOutputDir=%OUTPUT_DIR%" ^
        "/DOutputBaseFilename=%OUTPUT_BASENAME%" ^
        %WIN10_CERT_ARG% ^
        /DEnableSigning ^
        "/Ssigntool=signtool sign /v /fd sha256 /sha1 %SIGN_SHA1% /t %SIGN_TIMESTAMP_URL% $f" ^
        "%SCRIPT_DIR%MagicTrackpad2ForWindows.iss"
    if !errorlevel! neq 0 exit /b !errorlevel!
) else (
    echo Building unsigned installer...
    "%ISCC_PATH%" ^
        "/DAppVersion=%APP_VERSION%" ^
        "/DAmd64DriverDir=%AMD64_DRIVER_DIR%" ^
        "/DArm64DriverDir=%ARM64_DRIVER_DIR%" ^
        "/DAmd64ControlPanel=%AMD64_CONTROL_PANEL%" ^
        "/DArm64ControlPanel=%ARM64_CONTROL_PANEL%" ^
        "/DControlPanelExeName=%CONTROL_PANEL_NAME%" ^
        "/DIncludeArm64=%INCLUDE_ARM64%" ^
        "/DOutputDir=%OUTPUT_DIR%" ^
        "/DOutputBaseFilename=%OUTPUT_BASENAME%" ^
        %WIN10_CERT_ARG% ^
        "%SCRIPT_DIR%MagicTrackpad2ForWindows.iss"
    if !errorlevel! neq 0 exit /b !errorlevel!
)

echo Installer created: %OUTPUT_DIR%\%OUTPUT_BASENAME%.exe
exit /b 0
