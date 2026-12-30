;
; MagicTrackpad2ForWindows.iss
; Unified Windows Installer for Magic Trackpad 2 Precision Touchpad Driver
; and Control Panel (AMD64 and ARM64).
;
; Compile with Inno Setup 6 (ISCC.exe), e.g. via installer\build_installer.bat.
;

#ifndef AppVersion
  #define AppVersion "2026.3983.1.1000"
#endif

#ifndef Amd64DriverDir
  #define Amd64DriverDir "..\build\result\AMD64"
#endif

#ifndef Arm64DriverDir
  #define Arm64DriverDir "..\build\result\ARM64"
#endif

#ifndef Amd64ControlPanel
  #define Amd64ControlPanel "..\AmtPtpControlPanel.WinUI3\bin\publish\win-x64\AmtPtpControlPanel.WinUI3.exe"
#endif

#ifndef Arm64ControlPanel
  #define Arm64ControlPanel "..\AmtPtpControlPanel.WinUI3\bin\publish\win-arm64\AmtPtpControlPanel.WinUI3.exe"
#endif

#ifndef ControlPanelExeName
  #define ControlPanelExeName "AmtPtpControlPanel.WinUI3.exe"
#endif

#ifndef IncludeArm64
  #define IncludeArm64 "1"
#endif

#ifndef Win10CertFile
  #define Win10CertFile ""
#endif

#ifndef OutputDir
  #define OutputDir "..\build\result"
#endif

#ifndef OutputBaseFilename
  #define OutputBaseFilename "MagicTrackpad2ForWindows-Setup"
#endif

[Setup]
AppId={{E7C4A2B1-9F3D-4B8E-A5C2-6D1F8E3B9A40}
AppName=Magic Trackpad 2 for Windows
AppVersion={#AppVersion}
AppVerName=Magic Trackpad 2 for Windows {#AppVersion}
AppPublisher=Vito Plantamura
AppPublisherURL=https://github.com/vitoplantamura/MagicTrackpad2ForWindows
AppSupportURL=https://github.com/vitoplantamura/MagicTrackpad2ForWindows/issues
AppUpdatesURL=https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases
DefaultDirName={autopf}\MagicTrackpad2ForWindows
DefaultGroupName=Magic Trackpad 2 for Windows
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE
SetupIconFile=..\AmtPtpControlPanel.WinUI3\Resources\Icon1.ico
UninstallDisplayName=Magic Trackpad 2 for Windows
UninstallDisplayIcon={app}\{#ControlPanelExeName}
PrivilegesRequired=admin
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
VersionInfoVersion={#AppVersion}
VersionInfoProductName=Magic Trackpad 2 for Windows
VersionInfoDescription=Magic Trackpad 2 Precision Touchpad Driver and Control Panel Setup
#if VER >= 0x06030000
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#else
ArchitecturesAllowed=x64 arm64
ArchitecturesInstallIn64BitMode=x64 arm64
#endif
#ifdef EnableSigning
SignTool=signtool
SignedUninstaller=yes
#endif

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
; AMD64 driver package (keep Microsoft-signed binaries unmodified)
Source: "{#Amd64DriverDir}\AmtPtpDevice.inf"; DestDir: "{app}\driver"; Flags: ignoreversion; Check: not IsARM64
Source: "{#Amd64DriverDir}\AmtPtpDeviceUsbUm.dll"; DestDir: "{app}\driver"; Flags: ignoreversion; Check: not IsARM64
Source: "{#Amd64DriverDir}\AmtPtpHidFilter.sys"; DestDir: "{app}\driver"; Flags: ignoreversion; Check: not IsARM64
#if FileExists(Amd64DriverDir + "\AmtPtpDevice.cat")
Source: "{#Amd64DriverDir}\AmtPtpDevice.cat"; DestDir: "{app}\driver"; Flags: ignoreversion; Check: not IsARM64
#endif
Source: "{#Amd64ControlPanel}"; DestDir: "{app}"; DestName: "{#ControlPanelExeName}"; Flags: ignoreversion; Check: not IsARM64

#if IncludeArm64 == "1"
; ARM64 driver package (keep Microsoft-signed binaries unmodified)
Source: "{#Arm64DriverDir}\AmtPtpDevice.inf"; DestDir: "{app}\driver"; Flags: ignoreversion; Check: IsARM64
Source: "{#Arm64DriverDir}\AmtPtpDeviceUsbUm.dll"; DestDir: "{app}\driver"; Flags: ignoreversion; Check: IsARM64
Source: "{#Arm64DriverDir}\AmtPtpHidFilter.sys"; DestDir: "{app}\driver"; Flags: ignoreversion; Check: IsARM64
#if FileExists(Arm64DriverDir + "\AmtPtpDevice.cat")
Source: "{#Arm64DriverDir}\AmtPtpDevice.cat"; DestDir: "{app}\driver"; Flags: ignoreversion; Check: IsARM64
#endif
Source: "{#Arm64ControlPanel}"; DestDir: "{app}"; DestName: "{#ControlPanelExeName}"; Flags: ignoreversion; Check: IsARM64
#endif

#if Win10CertFile != ""
; Optional self-signed certificate for Windows 10 AMD64 (imported only after explicit user consent)
Source: "{#Win10CertFile}"; DestDir: "{app}\cert"; DestName: "MagicTrackpad2ForWindows.cer"; Flags: ignoreversion; Check: not IsARM64
#endif

[Icons]
Name: "{group}\Magic Trackpad 2 Control Panel"; Filename: "{app}\{#ControlPanelExeName}"; IconFilename: "{app}\{#ControlPanelExeName}"
Name: "{group}\Uninstall Magic Trackpad 2 for Windows"; Filename: "{uninstallexe}"

[Run]
Filename: "{app}\{#ControlPanelExeName}"; Description: "Launch Magic Trackpad 2 Control Panel"; Flags: nowait postinstall skipifsilent shellexec

[UninstallDelete]
Type: files; Name: "{app}\installed_driver.txt"
Type: filesandordirs; Name: "{app}\driver"
Type: filesandordirs; Name: "{app}\cert"
Type: dirifempty; Name: "{app}"

[Code]
#include "ConflictScanner.iss"

var
  ConflictPage: TWizardPage;
  ConflictStatusLabel: TNewStaticText;
  ConflictDetailsMemo: TNewMemo;
  UninstallAppButton: TNewButton;
  CleanDriversButton: TNewButton;
  RescanButton: TNewButton;

  Win10CertPage: TWizardPage;
  Win10CertInfoLabel: TNewStaticText;
  Win10CertConsentCheckBox: TNewCheckBox;

  Win10CertConsentGiven: Boolean;
  DriverRebootRequired: Boolean;

function HasBundledWin10Cert(): Boolean;
begin
#if Win10CertFile != ""
  Result := True;
#else
  Result := False;
#endif
end;

function HasBundledArm64(): Boolean;
begin
#if IncludeArm64 == "1"
  Result := True;
#else
  Result := False;
#endif
end;

function IsWindows11(): Boolean;
var
  Ver: TWindowsVersion;
begin
  GetWindowsVersionEx(Ver);
  Result := (Ver.Major > 10) or ((Ver.Major = 10) and (Ver.Build >= 22000));
end;

function IsWindows10(): Boolean;
var
  Ver: TWindowsVersion;
begin
  GetWindowsVersionEx(Ver);
  Result := (Ver.Major = 10) and (Ver.Build < 22000);
end;

function IsWin10Amd64(): Boolean;
begin
  Result := IsWindows10() and (not IsARM64);
end;

function IsWin10Arm64(): Boolean;
begin
  Result := IsWindows10() and IsARM64;
end;

function IsQuietCliRequested(): Boolean;
var
  I: Integer;
  Arg: string;
begin
  Result := WizardSilent();
  if Result then
    Exit;

  for I := 1 to ParamCount do
  begin
    Arg := AnsiLowercase(Trim(ParamStr(I)));
    if (Arg = '/quiet') or (Arg = '-quiet') or (Arg = '/qn') then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function GetArchitectureLabel(): string;
begin
  if IsARM64 then
    Result := 'ARM64'
  else
    Result := 'AMD64 (x64)';
end;

function GetOsLabel(): string;
var
  Ver: TWindowsVersion;
begin
  GetWindowsVersionEx(Ver);
  if IsWindows11() then
    Result := 'Windows 11 (Build ' + IntToStr(Ver.Build) + ')'
  else if IsWindows10() then
    Result := 'Windows 10 (Build ' + IntToStr(Ver.Build) + ')'
  else
    Result := 'Windows ' + IntToStr(Ver.Major) + '.' + IntToStr(Ver.Minor) + ' (Build ' + IntToStr(Ver.Build) + ')';
end;

function InitializeSetup(): Boolean;
var
  Ver: TWindowsVersion;
  SilentMode: Boolean;
begin
  Result := True;
  Win10CertConsentGiven := False;
  DriverRebootRequired := False;
  SilentMode := IsQuietCliRequested();

  GetWindowsVersionEx(Ver);
  Log('Detected OS: ' + GetOsLabel() + ', Architecture: ' + GetArchitectureLabel());

  // Block unsupported Windows versions (< Windows 10)
  if Ver.Major < 10 then
  begin
    if not SilentMode then
      MsgBox(
        'Magic Trackpad 2 for Windows requires Windows 10 (AMD64) or Windows 11 (AMD64/ARM64).' + #13#10 +
        'Detected OS: ' + GetOsLabel() + '.',
        mbCriticalError, MB_OK);
    Log('Aborting setup: Windows version < 10 is unsupported.');
    Result := False;
    Exit;
  end;

  // Block Windows 10 ARM64 (explicitly unsupported per README)
  if IsWin10Arm64() then
  begin
    if not SilentMode then
      MsgBox(
        'Windows 10 ARM64 is not supported by Magic Trackpad 2 for Windows.' + #13#10#13#10 +
        'Supported operating systems:' + #13#10 +
        '  - Windows 11 (AMD64 and ARM64)' + #13#10 +
        '  - Windows 10 (AMD64, via the self-signed Windows 10 package)' + #13#10#13#10 +
        'Please upgrade to Windows 11 ARM64 to use this driver on ARM64 hardware.',
        mbCriticalError, MB_OK);
    Log('Aborting setup: Windows 10 ARM64 is unsupported.');
    Result := False;
    Exit;
  end;

  // Block ARM64 if this build only bundles AMD64 (e.g. Windows 10 AMD64 package)
  if IsARM64 and (not HasBundledArm64()) then
  begin
    if not SilentMode then
      MsgBox(
        'This installer package only includes AMD64 (x64) drivers and cannot install on ARM64.' + #13#10 +
        'Please download the unified Windows 11 installer that includes ARM64 support.',
        mbCriticalError, MB_OK);
    Log('Aborting setup: ARM64 host on AMD64-only installer package.');
    Result := False;
    Exit;
  end;

  // Enforce conflict and certificate safety checks in silent/unattended mode
  if SilentMode then
  begin
    RunFullConflictScan();
    if HasBlockingConflicts() then
    begin
      Log('Aborting silent installation because conflicting software/drivers were detected:');
      Log(GetBlockingConflictSummary());
      Result := False;
      Exit;
    end;

    if IsWin10Amd64() and HasBundledWin10Cert() then
    begin
      Log('Aborting silent installation on Windows 10 AMD64: importing MagicTrackpad2ForWindows.cer requires explicit interactive user confirmation.');
      Result := False;
      Exit;
    end;
  end;
end;

procedure RefreshConflictPageUI();
var
  I: Integer;
  Details: string;
  BlockingFound, StaleFound: Boolean;
begin
  RunFullConflictScan();
  BlockingFound := HasBlockingConflicts();
  StaleFound := GetArrayLength(DetectedStaleDrivers) > 0;

  Details := 'System: ' + GetOsLabel() + ' - ' + GetArchitectureLabel() + #13#10#13#10;

  if BlockingFound then
  begin
    ConflictStatusLabel.Caption :=
      'BLOCKED: Conflicting software (Magic Utilities or Trackpad++) was detected.' + #13#10 +
      'Uninstall the conflicting application below, then click "Re-scan" to continue.';
    Details := Details + '=== BLOCKING CONFLICTS (must be removed before installation) ===' + #13#10;
    Details := Details + 'Leaving Magic Utilities or Trackpad++ installed can cause a Windows crash (KERNEL_MODE_HEAP_CORRUPTION).' + #13#10#13#10;

    for I := 0 to GetArrayLength(DetectedConflictApps) - 1 do
      Details := Details + '[App] ' + DetectedConflictApps[I].DisplayName + ' (' + DetectedConflictApps[I].Vendor + ') [' + DetectedConflictApps[I].Source + ']' + #13#10;

    for I := 0 to GetArrayLength(DetectedConflictServices) - 1 do
      Details := Details + '[Service] ' + DetectedConflictServices[I] + #13#10;

    for I := 0 to GetArrayLength(DetectedStaleDrivers) - 1 do
    begin
      if DetectedStaleDrivers[I].IsBlocking then
        Details := Details + '[Driver] ' + DetectedStaleDrivers[I].PublishedName + ' (' +
                   DetectedStaleDrivers[I].OriginalName + ' | ' + DetectedStaleDrivers[I].ProviderName +
                   ') - ' + DetectedStaleDrivers[I].ConflictReason + #13#10;
    end;
    Details := Details + #13#10;
  end
  else if HasNonBlockingStaleDrivers() then
  begin
    ConflictStatusLabel.Caption :=
      'Stale or previous trackpad drivers were found in the Windows Driver Store.' + #13#10 +
      'Click "Remove Stale Drivers..." for guided cleanup (recommended) or Next to continue.';
  end
  else
  begin
    ConflictStatusLabel.Caption :=
      'No conflicting applications or stale trackpad drivers were detected.' + #13#10 +
      'Click Next to proceed with installation.';
  end;

  if HasNonBlockingStaleDrivers() then
  begin
    Details := Details + '=== STALE / PREVIOUS DRIVER STORE PACKAGES ===' + #13#10;
    for I := 0 to GetArrayLength(DetectedStaleDrivers) - 1 do
    begin
      if not DetectedStaleDrivers[I].IsBlocking then
        Details := Details + '[Driver] ' + DetectedStaleDrivers[I].PublishedName + ' (' +
                   DetectedStaleDrivers[I].OriginalName + ' | ' + DetectedStaleDrivers[I].ProviderName +
                   ' | ' + DetectedStaleDrivers[I].DriverVersion + ') - ' +
                   DetectedStaleDrivers[I].ConflictReason + #13#10;
    end;
  end
  else if not BlockingFound then
  begin
    Details := Details + 'Checked:' + #13#10 +
               '  - Windows Uninstall registry keys (Magic Utilities, Trackpad++)' + #13#10 +
               '  - Active Windows services (Magic Utilities, Trackpad++)' + #13#10 +
               '  - Driver Store packages via pnputil /enum-drivers (Magic Utilities, Trackpad++, imbushuo, older AmtPtpDevice.inf, 2021 Apple driver)' + #13#10#13#10 +
               'Result: Ready to install.';
  end;

  ConflictDetailsMemo.Text := Details;
  UninstallAppButton.Enabled := BlockingFound;
  CleanDriversButton.Enabled := StaleFound;

  if WizardForm.CurPageID = ConflictPage.ID then
    WizardForm.NextButton.Enabled := not BlockingFound;
end;

procedure OnUninstallAppClick(Sender: TObject);
var
  ErrMsg: string;
  ShellErr: Integer;
begin
  if GetArrayLength(DetectedConflictApps) > 0 then
  begin
    if MsgBox(
         'Launch the vendor uninstaller for "' + DetectedConflictApps[0].DisplayName + '"?' + #13#10#13#10 +
         'Follow the vendor uninstaller prompts to remove the application, then this installer will automatically re-scan.',
         mbConfirmation, MB_YESNO) <> IDYES then
      Exit;

    if not LaunchVendorUninstaller(DetectedConflictApps[0], ErrMsg) then
      MsgBox(ErrMsg, mbError, MB_OK);
  end
  else
  begin
    if MsgBox(
         'Conflicting Magic Utilities or Trackpad++ services/drivers remain on this system, but no Uninstall registry entry was found.' + #13#10#13#10 +
         'Would you like to open Windows Settings > Apps to check for remaining software? ' +
         'If only leftover Driver Store entries remain, use "Remove Stale Drivers...".',
         mbConfirmation, MB_YESNO) = IDYES then
    begin
      ShellExec('open', 'ms-settings:appsfeatures', '', '', SW_SHOWNORMAL, ewNoWait, ShellErr);
    end;
  end;

  RefreshConflictPageUI();
end;

procedure OnCleanDriversClick(Sender: TObject);
var
  I, ExitCode, RemovedCount, FailedCount: Integer;
  ConfirmList, OutputText, FailureDetails: string;
begin
  if GetArrayLength(DetectedStaleDrivers) = 0 then
    Exit;

  ConfirmList := 'The following Driver Store packages will be removed using:' + #13#10 +
                 '  pnputil /delete-driver <oem.inf> /uninstall /force' + #13#10#13#10;
  for I := 0 to GetArrayLength(DetectedStaleDrivers) - 1 do
  begin
    ConfirmList := ConfirmList + '  - ' + DetectedStaleDrivers[I].PublishedName + ' (' +
                   DetectedStaleDrivers[I].OriginalName + ' - ' +
                   DetectedStaleDrivers[I].ConflictReason + ')' + #13#10;
  end;
  ConfirmList := ConfirmList + #13#10 + 'Do you want to proceed with removing these driver packages?';

  if MsgBox(ConfirmList, mbConfirmation, MB_YESNO) <> IDYES then
    Exit;

  RemovedCount := 0;
  FailedCount := 0;
  FailureDetails := '';

  for I := 0 to GetArrayLength(DetectedStaleDrivers) - 1 do
  begin
    if DeleteDriverPackage(DetectedStaleDrivers[I].PublishedName, OutputText, ExitCode) then
      RemovedCount := RemovedCount + 1
    else
    begin
      FailedCount := FailedCount + 1;
      FailureDetails := FailureDetails + DetectedStaleDrivers[I].PublishedName +
                        ' (exit code ' + IntToStr(ExitCode) + '): ' + Trim(OutputText) + #13#10;
    end;
  end;

  if FailedCount = 0 then
    MsgBox('Successfully removed ' + IntToStr(RemovedCount) + ' stale driver package(s).', mbInformation, MB_OK)
  else
    MsgBox(
      'Removed ' + IntToStr(RemovedCount) + ' package(s), but ' + IntToStr(FailedCount) + ' failed:' + #13#10#13#10 +
      FailureDetails + #13#10 +
      'If a driver is currently locked by an active service or application, uninstall that application first or reboot and re-run setup.',
      mbError, MB_OK);

  RefreshConflictPageUI();
end;

procedure OnRescanClick(Sender: TObject);
begin
  RefreshConflictPageUI();
end;

procedure OnWin10CertConsentClick(Sender: TObject);
begin
  Win10CertConsentGiven := Win10CertConsentCheckBox.Checked;
  if WizardForm.CurPageID = Win10CertPage.ID then
    WizardForm.NextButton.Enabled := Win10CertConsentGiven;
end;

procedure InitializeWizard();
var
  BtnTop, BtnWidth, BtnHeight, Gap: Integer;
begin
  // 1. Pre-install Conflict Scanner Page
  ConflictPage := CreateCustomPage(
    wpWelcome,
    'Pre-Install Driver Conflict Check',
    'Scanning for conflicting software, services, and stale Driver Store packages.'
  );

  ConflictStatusLabel := TNewStaticText.Create(ConflictPage);
  ConflictStatusLabel.Parent := ConflictPage.Surface;
  ConflictStatusLabel.Left := 0;
  ConflictStatusLabel.Top := 0;
  ConflictStatusLabel.Width := ConflictPage.SurfaceWidth;
  ConflictStatusLabel.Height := ScaleY(36);
  ConflictStatusLabel.WordWrap := True;

  BtnHeight := ScaleY(26);
  BtnTop := ConflictPage.SurfaceHeight - BtnHeight;
  Gap := ScaleX(8);
  BtnWidth := (ConflictPage.SurfaceWidth - (2 * Gap)) div 3;

  ConflictDetailsMemo := TNewMemo.Create(ConflictPage);
  ConflictDetailsMemo.Parent := ConflictPage.Surface;
  ConflictDetailsMemo.Left := 0;
  ConflictDetailsMemo.Top := ConflictStatusLabel.Top + ConflictStatusLabel.Height + ScaleY(6);
  ConflictDetailsMemo.Width := ConflictPage.SurfaceWidth;
  ConflictDetailsMemo.Height := BtnTop - ConflictDetailsMemo.Top - ScaleY(10);
  ConflictDetailsMemo.ReadOnly := True;
  ConflictDetailsMemo.ScrollBars := ssVertical;

  UninstallAppButton := TNewButton.Create(ConflictPage);
  UninstallAppButton.Parent := ConflictPage.Surface;
  UninstallAppButton.Left := 0;
  UninstallAppButton.Top := BtnTop;
  UninstallAppButton.Width := BtnWidth;
  UninstallAppButton.Height := BtnHeight;
  UninstallAppButton.Caption := 'Uninstall Conflicting App...';
  UninstallAppButton.OnClick := @OnUninstallAppClick;

  CleanDriversButton := TNewButton.Create(ConflictPage);
  CleanDriversButton.Parent := ConflictPage.Surface;
  CleanDriversButton.Left := BtnWidth + Gap;
  CleanDriversButton.Top := BtnTop;
  CleanDriversButton.Width := BtnWidth;
  CleanDriversButton.Height := BtnHeight;
  CleanDriversButton.Caption := 'Remove Stale Drivers...';
  CleanDriversButton.OnClick := @OnCleanDriversClick;

  RescanButton := TNewButton.Create(ConflictPage);
  RescanButton.Parent := ConflictPage.Surface;
  RescanButton.Left := (BtnWidth + Gap) * 2;
  RescanButton.Top := BtnTop;
  RescanButton.Width := ConflictPage.SurfaceWidth - RescanButton.Left;
  RescanButton.Height := BtnHeight;
  RescanButton.Caption := 'Re-scan';
  RescanButton.OnClick := @OnRescanClick;

  // 2. Windows 10 AMD64 Self-Signed Certificate Consent Page
  Win10CertPage := CreateCustomPage(
    ConflictPage.ID,
    'Windows 10 Self-Signed Driver Certificate',
    'Windows 10 AMD64 requires trusting the self-signed driver certificate before installation.'
  );

  Win10CertInfoLabel := TNewStaticText.Create(Win10CertPage);
  Win10CertInfoLabel.Parent := Win10CertPage.Surface;
  Win10CertInfoLabel.Left := 0;
  Win10CertInfoLabel.Top := 0;
  Win10CertInfoLabel.Width := Win10CertPage.SurfaceWidth;
  Win10CertInfoLabel.Height := ScaleY(120);
  Win10CertInfoLabel.WordWrap := True;

  if HasBundledWin10Cert() then
  begin
    Win10CertInfoLabel.Caption :=
      'You are installing on Windows 10 AMD64. Because Microsoft EV attestation signing for this driver targets Windows 11, ' +
      'Windows 10 AMD64 uses a self-signed driver catalog signed with MagicTrackpad2ForWindows.cer.' + #13#10#13#10 +
      'With your explicit permission, setup will import MagicTrackpad2ForWindows.cer into:' + #13#10 +
      '  - Local Machine\Trusted Root Certification Authorities (Root)' + #13#10 +
      '  - Local Machine\Trusted Publishers (TrustedPublisher)' + #13#10#13#10 +
      'No certificate will be imported unless you check the consent box below.';
  end
  else
  begin
    Win10CertInfoLabel.Caption :=
      'You are running on Windows 10 AMD64, but this installer package does not bundle MagicTrackpad2ForWindows.cer.' + #13#10#13#10 +
      'Windows 10 AMD64 requires the dedicated Windows 10 self-signed installer package (built with make_win10.bat) ' +
      'unless the signing certificate is already trusted on this machine.';
  end;

  Win10CertConsentCheckBox := TNewCheckBox.Create(Win10CertPage);
  Win10CertConsentCheckBox.Parent := Win10CertPage.Surface;
  Win10CertConsentCheckBox.Left := 0;
  Win10CertConsentCheckBox.Top := Win10CertInfoLabel.Top + Win10CertInfoLabel.Height + ScaleY(12);
  Win10CertConsentCheckBox.Width := Win10CertPage.SurfaceWidth;
  Win10CertConsentCheckBox.Height := ScaleY(36);
  Win10CertConsentCheckBox.Checked := False;
  Win10CertConsentCheckBox.Caption := 'I understand and authorize importing MagicTrackpad2ForWindows.cer into Windows certificate stores.';
  Win10CertConsentCheckBox.Visible := HasBundledWin10Cert();
  Win10CertConsentCheckBox.OnClick := @OnWin10CertConsentClick;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  if PageID = Win10CertPage.ID then
    Result := not IsWin10Amd64();
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = ConflictPage.ID then
    RefreshConflictPageUI()
  else if CurPageID = Win10CertPage.ID then
  begin
    if HasBundledWin10Cert() then
      WizardForm.NextButton.Enabled := Win10CertConsentCheckBox.Checked
    else
      WizardForm.NextButton.Enabled := True;
  end;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;

  if CurPageID = ConflictPage.ID then
  begin
    if HasBlockingConflicts() then
    begin
      MsgBox(
        'Installation cannot continue while Magic Utilities or Trackpad++ is present.' + #13#10 +
        'Please uninstall the conflicting software and click Re-scan.',
        mbError, MB_OK);
      Result := False;
      Exit;
    end;

    if HasNonBlockingStaleDrivers() then
    begin
      if MsgBox(
           'One or more previous or conflicting Driver Store packages (imbushuo, older AmtPtpDevice.inf, or 2021 Apple driver) are still installed.' + #13#10#13#10 +
           'Continuing without removing them can cause duplicate device errors in Device Manager.' + #13#10 +
           'Click Yes to continue anyway, or No to stay on this page and click "Remove Stale Drivers...".',
           mbConfirmation, MB_YESNO) <> IDYES then
      begin
        Result := False;
        Exit;
      end;
    end;
  end
  else if CurPageID = Win10CertPage.ID then
  begin
    if HasBundledWin10Cert() and (not Win10CertConsentCheckBox.Checked) then
    begin
      MsgBox(
        'You must explicitly authorize importing MagicTrackpad2ForWindows.cer to install the self-signed driver on Windows 10 AMD64.',
        mbError, MB_OK);
      Result := False;
      Exit;
    end;
    Win10CertConsentGiven := Win10CertConsentCheckBox.Checked;
  end;
end;

function ImportWin10Certificate(var ErrorDetails: string): Boolean;
var
  CertPath, CertUtilPath, OutFile, OutputText: string;
  ExitCode: Integer;
begin
  Result := False;
  ErrorDetails := '';
  CertPath := ExpandConstant('{app}\cert\MagicTrackpad2ForWindows.cer');
  CertUtilPath := ExpandConstant('{sys}\certutil.exe');
  OutFile := ExpandConstant('{tmp}\certutil_import.txt');

  if not FileExists(CertPath) then
  begin
    ErrorDetails := 'Certificate file not found: ' + CertPath;
    Exit;
  end;

  DeleteFile(OutFile);
  if (not RunCommandCaptureOutput('"' + CertUtilPath + '" -addstore -f Root "' + CertPath + '"', OutFile, ExitCode)) or (ExitCode <> 0) then
  begin
    OutputText := LoadFileAsText(OutFile);
    ErrorDetails := 'Failed to import certificate into Trusted Root store (exit code ' + IntToStr(ExitCode) + ').' + #13#10 + OutputText;
    Exit;
  end;

  DeleteFile(OutFile);
  if (not RunCommandCaptureOutput('"' + CertUtilPath + '" -addstore -f TrustedPublisher "' + CertPath + '"', OutFile, ExitCode)) or (ExitCode <> 0) then
  begin
    OutputText := LoadFileAsText(OutFile);
    ErrorDetails := 'Failed to import certificate into Trusted Publishers store (exit code ' + IntToStr(ExitCode) + ').' + #13#10 + OutputText;
    Exit;
  end;

  Result := True;
end;

procedure RecordInstalledDriverOemInfs();
var
  OemInfs: TArrayOfString;
  RecordPath: string;
begin
  OemInfs := FindInstalledAmtPtpOemInfs();
  RecordPath := ExpandConstant('{app}\installed_driver.txt');
  if GetArrayLength(OemInfs) > 0 then
    SaveStringsToFile(RecordPath, OemInfs, False);
end;

procedure InstallDriverPackage();
var
  InfPath, OutFile, OutputText, CertErr: string;
  ExitCode: Integer;
  ExecOk: Boolean;
begin
  // On Windows 10 AMD64, import the self-signed certificate only if explicitly authorized by the user
  if IsWin10Amd64() and HasBundledWin10Cert() then
  begin
    if not Win10CertConsentGiven then
    begin
      Log('Skipping certificate import because user consent was not granted.');
      Exit;
    end;

    if not ImportWin10Certificate(CertErr) then
    begin
      Log('Windows 10 certificate import failed: ' + CertErr);
      if not IsQuietCliRequested() then
        MsgBox(
          'Failed to import MagicTrackpad2ForWindows.cer:' + #13#10#13#10 + CertErr + #13#10#13#10 +
          'Driver installation cannot proceed without trusting the self-signed certificate on Windows 10.',
          mbError, MB_OK);
      Exit;
    end;
  end;

  InfPath := ExpandConstant('{app}\driver\AmtPtpDevice.inf');
  OutFile := ExpandConstant('{tmp}\pnputil_install.txt');
  DeleteFile(OutFile);

  ExecOk := RunPnpUtil('/add-driver "' + InfPath + '" /install', OutFile, ExitCode);
  OutputText := LoadFileAsText(OutFile);
  Log('pnputil /add-driver exit code: ' + IntToStr(ExitCode));
  Log(OutputText);

  if ExecOk and ((ExitCode = 0) or (ExitCode = 3010) or (ExitCode = 259)) then
  begin
    if ExitCode = 3010 then
      DriverRebootRequired := True;
    RecordInstalledDriverOemInfs();
  end
  else
  begin
    if not IsQuietCliRequested() then
      MsgBox(
        'Driver installation via pnputil failed (exit code ' + IntToStr(ExitCode) + ').' + #13#10#13#10 +
        'Details:' + #13#10 + Trim(OutputText) + #13#10#13#10 +
        'Remediation steps:' + #13#10 +
        '  1. Ensure Magic Utilities, Trackpad++, and stale Apple/imbushuo drivers are completely removed.' + #13#10 +
        '  2. On Windows 10 AMD64, ensure MagicTrackpad2ForWindows.cer is trusted in Root and TrustedPublisher stores.' + #13#10 +
        '  3. Check Device Manager for any remaining warning icons under Human Interface Devices.' + #13#10 +
        '  4. You can retry manually from an Administrator terminal:' + #13#10 +
        '     pnputil /add-driver "' + InfPath + '" /install',
        mbError, MB_OK);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    InstallDriverPackage();
end;

function NeedRestart(): Boolean;
begin
  Result := DriverRebootRequired;
end;

procedure UninstallDriverPackages();
var
  RecordPath, OutputText: string;
  RecordedInfs, LiveInfs, AllInfs: TArrayOfString;
  I, J, Count, ExitCode: Integer;
  AlreadyAdded: Boolean;
begin
  SetArrayLength(AllInfs, 0);
  Count := 0;

  // 1. Load OEM INF names recorded during installation
  RecordPath := ExpandConstant('{app}\installed_driver.txt');
  if FileExists(RecordPath) and LoadStringsFromFile(RecordPath, RecordedInfs) then
  begin
    for I := 0 to GetArrayLength(RecordedInfs) - 1 do
    begin
      if IsOemInfName(RecordedInfs[I]) then
      begin
        SetArrayLength(AllInfs, Count + 1);
        AllInfs[Count] := Trim(RecordedInfs[I]);
        Count := Count + 1;
      end;
    end;
  end;

  // 2. Also query Driver Store for any staged AmtPtpDevice.inf published by this project
  LiveInfs := FindInstalledAmtPtpOemInfs();
  for I := 0 to GetArrayLength(LiveInfs) - 1 do
  begin
    AlreadyAdded := False;
    for J := 0 to Count - 1 do
    begin
      if AnsiLowercase(AllInfs[J]) = AnsiLowercase(LiveInfs[I]) then
      begin
        AlreadyAdded := True;
        Break;
      end;
    end;
    if not AlreadyAdded then
    begin
      SetArrayLength(AllInfs, Count + 1);
      AllInfs[Count] := LiveInfs[I];
      Count := Count + 1;
    end;
  end;

  // 3. Remove each staged driver package from the Driver Store
  for I := 0 to Count - 1 do
  begin
    Log('Uninstalling driver package: ' + AllInfs[I]);
    DeleteDriverPackage(AllInfs[I], OutputText, ExitCode);
    Log('pnputil /delete-driver ' + AllInfs[I] + ' exit code: ' + IntToStr(ExitCode));
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    UninstallDriverPackages();
end;
