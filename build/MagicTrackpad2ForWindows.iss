; Unified Inno Setup installer for Magic Trackpad 2 for Windows
; Bundles AMD64 and ARM64 driver packages and matching WinUI 3 Control Panel binaries.

#ifndef AppVersion
  #define AppVersion "2026.3983.1.1000"
#endif

#ifndef SourceDir
  #define SourceDir "result"
#endif

#ifndef OutputDir
  #define OutputDir "result"
#endif

#ifndef OutputBaseFilename
  #define OutputBaseFilename "MagicTrackpad2ForWindows-Setup"
#endif

#ifndef IncludeAmd64
  #define IncludeAmd64 1
#endif

#ifndef IncludeArm64
  #define IncludeArm64 1
#endif

#define AppName "Magic Trackpad 2 for Windows"
#define AppPublisher "Vito Plantamura"
#define AppURL "https://github.com/vitoplantamura/MagicTrackpad2ForWindows"
#define ControlPanelName "Magic Trackpad 2 Control Panel"
#define ControlPanelExeName "AmtPtpControlPanel.WinUI3.exe"

[Setup]
AppId={{8D6E7B42-3C5A-4E19-9F2B-6A1C8E4D5F30}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}/issues
AppUpdatesURL={#AppURL}/releases
DefaultDirName={autopf}\MagicTrackpad2ForWindows
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
SetupIconFile=..\AmtPtpControlPanel.WinUI3\Resources\Icon1.ico
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#ControlPanelExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
MinVersion=10.0.17763
#if VER >= 0x06030000
ArchitecturesAllowed=x64os or arm64
ArchitecturesInstallIn64BitMode=x64os or arm64
#else
ArchitecturesAllowed=x64 arm64
ArchitecturesInstallIn64BitMode=x64 arm64
#endif
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
#if IncludeAmd64
Source: "{#SourceDir}\AmtPtpControlPanel.WinUI3-amd64.exe"; DestDir: "{app}"; DestName: "{#ControlPanelExeName}"; Flags: ignoreversion; Check: not IsARM64
Source: "{#SourceDir}\AMD64\AmtPtpDevice.inf"; DestDir: "{app}\Driver"; Flags: ignoreversion; Check: not IsARM64
Source: "{#SourceDir}\AMD64\AmtPtpDeviceUsbUm.dll"; DestDir: "{app}\Driver"; Flags: ignoreversion; Check: not IsARM64
Source: "{#SourceDir}\AMD64\AmtPtpHidFilter.sys"; DestDir: "{app}\Driver"; Flags: ignoreversion; Check: not IsARM64
#if FileExists(SourceDir + "\AMD64\AmtPtpDevice.cat")
Source: "{#SourceDir}\AMD64\AmtPtpDevice.cat"; DestDir: "{app}\Driver"; Flags: ignoreversion; Check: not IsARM64
#endif
#endif

#if IncludeArm64
Source: "{#SourceDir}\AmtPtpControlPanel.WinUI3-arm64.exe"; DestDir: "{app}"; DestName: "{#ControlPanelExeName}"; Flags: ignoreversion; Check: IsARM64
Source: "{#SourceDir}\ARM64\AmtPtpDevice.inf"; DestDir: "{app}\Driver"; Flags: ignoreversion; Check: IsARM64
Source: "{#SourceDir}\ARM64\AmtPtpDeviceUsbUm.dll"; DestDir: "{app}\Driver"; Flags: ignoreversion; Check: IsARM64
Source: "{#SourceDir}\ARM64\AmtPtpHidFilter.sys"; DestDir: "{app}\Driver"; Flags: ignoreversion; Check: IsARM64
#if FileExists(SourceDir + "\ARM64\AmtPtpDevice.cat")
Source: "{#SourceDir}\ARM64\AmtPtpDevice.cat"; DestDir: "{app}\Driver"; Flags: ignoreversion; Check: IsARM64
#endif
#endif

#if FileExists(SourceDir + "\MagicTrackpad2ForWindows.cer")
Source: "{#SourceDir}\MagicTrackpad2ForWindows.cer"; DestDir: "{app}\Driver"; Flags: ignoreversion; Check: IsWin10Amd64
#endif

[Icons]
Name: "{commonprograms}\{#ControlPanelName}"; Filename: "{app}\{#ControlPanelExeName}"; Comment: "Configure Magic Trackpad 2 haptic feedback, precision, and settings"
Name: "{commondesktop}\{#ControlPanelName}"; Filename: "{app}\{#ControlPanelExeName}"; Tasks: desktopicon; Comment: "Configure Magic Trackpad 2 haptic feedback, precision, and settings"

[Run]
Filename: "{app}\{#ControlPanelExeName}"; Parameters: "--sync-settings"; StatusMsg: "Syncing Magic Trackpad 2 settings..."; Flags: runhidden waituntilterminated; Check: DriverInstallSucceeded
Filename: "{app}\{#ControlPanelExeName}"; Description: "{cm:LaunchProgram,{#ControlPanelName}}"; Flags: nowait postinstall skipifsilent unchecked; Check: DriverInstallSucceeded

[Code]
const
  HID_CLASS_GUID = '{745a17a0-74d3-11d0-b6fe-00a0c90f57da}';
  MOUSE_CLASS_GUID = '{4d36e96f-e325-11ce-bfc1-08002be10318}';

var
  Win10CertApproved: Boolean;
  DriverInstallOk: Boolean;
  DriverNeedsRestart: Boolean;

function IsWin10(): Boolean;
var
  Version: TWindowsVersion;
begin
  GetWindowsVersionEx(Version);
  Result := (Version.Major = 10) and (Version.Build < 22000);
end;

function IsWin10Amd64(): Boolean;
begin
  Result := IsWin10() and (not IsARM64);
end;

function DriverInstallSucceeded(): Boolean;
begin
  Result := DriverInstallOk;
end;

function HasUninstallEntry(const RootKey: Integer; const SubKeyPath, PatternLower: String): Boolean;
var
  Names: TArrayOfString;
  I: Integer;
  DisplayName: String;
begin
  Result := False;
  if not RegGetSubkeyNames(RootKey, SubKeyPath, Names) then
    Exit;

  for I := 0 to GetArrayLength(Names) - 1 do
  begin
    if RegQueryStringValue(RootKey, SubKeyPath + '\' + Names[I], 'DisplayName', DisplayName) then
    begin
      if Pos(PatternLower, Lowercase(DisplayName)) > 0 then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;
end;

function IsAppInstalled(const PatternLower, FolderName: String): Boolean;
const
  UninstallKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall';
begin
  Result :=
    HasUninstallEntry(HKLM64, UninstallKey, PatternLower) or
    HasUninstallEntry(HKLM32, UninstallKey, PatternLower) or
    HasUninstallEntry(HKCU, UninstallKey, PatternLower) or
    DirExists(ExpandConstant('{commonpf}\' + FolderName)) or
    DirExists(ExpandConstant('{commonpf32}\' + FolderName));
end;

function CheckConflictingSoftware(): Boolean;
var
  FoundApps: String;
  MessageText: String;
begin
  Result := True;
  FoundApps := '';

  if IsAppInstalled('magic utilities', 'Magic Utilities') then
    FoundApps := FoundApps + '  - Magic Utilities' + #13#10;

  if IsAppInstalled('trackpad++', 'Trackpad++') then
    FoundApps := FoundApps + '  - Trackpad++' + #13#10;

  if FoundApps <> '' then
  begin
    MessageText :=
      'The following conflicting software was detected on this computer:' + #13#10 + #13#10 +
      FoundApps + #13#10 +
      'These applications conflict with the Magic Trackpad 2 Precision Touchpad driver and ' +
      'must be uninstalled via Windows Settings -> Apps -> Installed apps before installing.' + #13#10 + #13#10 +
      'Do you want to abort setup now so you can uninstall them first? (Recommended)';

    if SuppressibleMsgBox(MessageText, mbConfirmation, MB_YESNO, IDYES) = IDYES then
      Result := False;
  end;
end;

function PromptWin10CertificateTrust(): Boolean;
var
  PromptText: String;
begin
  PromptText :=
    'Windows 10 AMD64 requires a self-signed driver package.' + #13#10 + #13#10 +
    'Before installing the driver, setup needs your permission to trust ' +
    'MagicTrackpad2ForWindows.cer by adding it to the following Local Machine certificate stores:' + #13#10 +
    '  - Trusted Publishers (LocalMachine\TrustedPublisher)' + #13#10 +
    '  - Trusted Root Certification Authorities (LocalMachine\Root)' + #13#10 + #13#10 +
    'Do you want to trust MagicTrackpad2ForWindows.cer and continue installing the driver?';

  { Never install a self-signed root certificate silently without an explicit user prompt. }
  Result := (MsgBox(PromptText, mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES);
end;

function InstallWin10Certificate(const CertPath: String): Boolean;
var
  ResultCode: Integer;
  CertUtilPath: String;
begin
  Result := False;
  if not FileExists(CertPath) then
  begin
    MsgBox(
      'MagicTrackpad2ForWindows.cer was not found in this installer package.' + #13#10 + #13#10 +
      'Windows 10 AMD64 requires the self-signed Windows 10 installer package that bundles ' +
      'MagicTrackpad2ForWindows.cer. Driver installation has been cancelled.',
      mbError, MB_OK);
    Exit;
  end;

  CertUtilPath := ExpandConstant('{sys}\certutil.exe');

  Log('Adding MagicTrackpad2ForWindows.cer to LocalMachine\TrustedPublisher...');
  if (not Exec(CertUtilPath, '-addstore TrustedPublisher "' + CertPath + '"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode)) or (ResultCode <> 0) then
  begin
    MsgBox(
      'Failed to add MagicTrackpad2ForWindows.cer to LocalMachine\TrustedPublisher (exit code ' +
      IntToStr(ResultCode) + '). Driver installation cannot continue.',
      mbError, MB_OK);
    Exit;
  end;

  Log('Adding MagicTrackpad2ForWindows.cer to LocalMachine\Root...');
  if (not Exec(CertUtilPath, '-addstore Root "' + CertPath + '"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode)) or (ResultCode <> 0) then
  begin
    MsgBox(
      'Failed to add MagicTrackpad2ForWindows.cer to LocalMachine\Root (exit code ' +
      IntToStr(ResultCode) + '). Driver installation cannot continue.',
      mbError, MB_OK);
    Exit;
  end;

  Result := True;
end;

function ExtractColonValue(const Line: String): String;
var
  ColonPos: Integer;
begin
  ColonPos := Pos(':', Line);
  if ColonPos > 0 then
    Result := Trim(Copy(Line, ColonPos + 1, Length(Line) - ColonPos))
  else
    Result := '';
end;

function StartsWithOemInf(const Value: String): Boolean;
var
  LowerVal: String;
  Len: Integer;
begin
  LowerVal := Lowercase(Trim(Value));
  Len := Length(LowerVal);
  Result := (Len > 7) and (Copy(LowerVal, 1, 3) = 'oem') and (Copy(LowerVal, Len - 3, 4) = '.inf');
end;

function EndsWithInf(const Value: String): Boolean;
var
  LowerVal: String;
  Len: Integer;
begin
  LowerVal := Lowercase(Trim(Value));
  Len := Length(LowerVal);
  Result := (Len > 4) and (Copy(LowerVal, Len - 3, 4) = '.inf');
end;

function ShouldRemoveDriverPackage(const OriginalName, BlockText: String; const RemoveAppleDrivers: Boolean): Boolean;
var
  IsInputClass: Boolean;
  IsTrackpadInf: Boolean;
begin
  Result := False;

  { Match AmtPtpDevice / AmtPtpHidFilter / imbushuo / Vito Plantamura packages }
  if (Pos('amtptp', OriginalName) > 0) or
     (Pos('bingxing wang', BlockText) > 0) or
     (Pos('imbushuo', BlockText) > 0) or
     (Pos('vito plantamura', BlockText) > 0) then
  begin
    Result := True;
    Exit;
  end;

  { Match official Apple trackpad/touchpad drivers without touching unrelated Apple drivers }
  if RemoveAppleDrivers and (Pos('apple', BlockText) > 0) then
  begin
    IsInputClass :=
      (Pos(HID_CLASS_GUID, BlockText) > 0) or
      (Pos(MOUSE_CLASS_GUID, BlockText) > 0);
    IsTrackpadInf :=
      (Pos('trackpad', OriginalName) > 0) or
      (Pos('mtp', OriginalName) > 0) or
      (Pos('ptp', OriginalName) > 0) or
      (Pos('precision', OriginalName) > 0);

    if IsInputClass and IsTrackpadInf then
      Result := True;
  end;
end;

procedure DeleteDriverPackage(const PnpUtilPath, PublishedName: String);
var
  ResultCode: Integer;
begin
  Log('Removing existing driver package from DriverStore: ' + PublishedName);
  if Exec(PnpUtilPath, '/delete-driver ' + PublishedName + ' /uninstall /force', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Log('pnputil /delete-driver ' + PublishedName + ' exited with code ' + IntToStr(ResultCode))
  else
    Log('Failed to execute pnputil /delete-driver for ' + PublishedName);
end;

procedure RemoveExistingDrivers(const RemoveAppleDrivers: Boolean);
var
  PnpUtilPath: String;
  CmdPath: String;
  OutputFile: String;
  Lines: TArrayOfString;
  I: Integer;
  Line, Val: String;
  PublishedName, OriginalName, BlockText: String;
  ResultCode: Integer;
begin
  PnpUtilPath := ExpandConstant('{sys}\pnputil.exe');
  CmdPath := ExpandConstant('{sys}\cmd.exe');
  OutputFile := ExpandConstant('{tmp}\pnputil_enum_drivers.txt');

  if not Exec(CmdPath, '/C chcp 65001 >nul & "' + PnpUtilPath + '" /enum-drivers > "' + OutputFile + '"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Log('Failed to run pnputil /enum-drivers.');
    Exit;
  end;

  if not LoadStringsFromFile(OutputFile, Lines) then
  begin
    Log('Failed to read pnputil /enum-drivers output.');
    Exit;
  end;

  PublishedName := '';
  OriginalName := '';
  BlockText := '';

  for I := 0 to GetArrayLength(Lines) - 1 do
  begin
    Line := Trim(Lines[I]);
    if Line = '' then
    begin
      if (PublishedName <> '') and ShouldRemoveDriverPackage(OriginalName, BlockText, RemoveAppleDrivers) then
        DeleteDriverPackage(PnpUtilPath, PublishedName);

      PublishedName := '';
      OriginalName := '';
      BlockText := '';
    end
    else
    begin
      Val := ExtractColonValue(Line);
      if Val <> '' then
      begin
        if (PublishedName = '') and StartsWithOemInf(Val) then
          PublishedName := Lowercase(Val)
        else if (OriginalName = '') and EndsWithInf(Val) then
          OriginalName := Lowercase(Val);

        BlockText := BlockText + ' ' + Lowercase(Val);
      end;
    end;
  end;

  { Handle final block if file does not end with a blank line }
  if (PublishedName <> '') and ShouldRemoveDriverPackage(OriginalName, BlockText, RemoveAppleDrivers) then
    DeleteDriverPackage(PnpUtilPath, PublishedName);

  DeleteFile(OutputFile);
end;

function InstallDriverPackage(): Boolean;
var
  PnpUtilPath: String;
  InfPath: String;
  ResultCode: Integer;
begin
  Result := False;
  PnpUtilPath := ExpandConstant('{sys}\pnputil.exe');
  InfPath := ExpandConstant('{app}\Driver\AmtPtpDevice.inf');

  if not FileExists(InfPath) then
  begin
    MsgBox('Driver INF file not found: ' + InfPath, mbError, MB_OK);
    Exit;
  end;

  Log('Installing driver INF: ' + InfPath);
  if not Exec(PnpUtilPath, '/add-driver "' + InfPath + '" /install', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    MsgBox('Failed to execute pnputil.exe to install the driver.', mbError, MB_OK);
    Exit;
  end;

  Log('pnputil /add-driver exited with code ' + IntToStr(ResultCode));

  { 0 = success, 259 = staged (no matching device currently connected), 3010 = success, reboot required }
  if (ResultCode = 0) or (ResultCode = 259) or (ResultCode = 3010) then
  begin
    if ResultCode = 3010 then
      DriverNeedsRestart := True;
    Result := True;
  end
  else
  begin
    MsgBox(
      'Driver installation failed (pnputil exit code ' + IntToStr(ResultCode) + ').' + #13#10 + #13#10 +
      'Please make sure conflicting drivers are removed and try running the installer again.',
      mbError, MB_OK);
  end;
end;

function InitializeSetup(): Boolean;
begin
  Win10CertApproved := False;
  DriverInstallOk := False;
  DriverNeedsRestart := False;

  { Requirement 2: Detect Windows version and CPU architecture; block Windows 10 ARM64 }
  if IsWin10() and IsARM64 then
  begin
    MsgBox(
      'Windows 10 ARM64 is not supported.' + #13#10 + #13#10 +
      'Magic Trackpad 2 for Windows supports Windows 11 (AMD64 and ARM64) and Windows 10 (AMD64 only).' + #13#10 +
      'No changes have been made to your system.',
      mbCriticalError, MB_OK);
    Result := False;
    Exit;
  end;

#if !IncludeArm64
  if IsARM64 then
  begin
    MsgBox(
      'This installer package contains AMD64 binaries only and cannot be installed on ARM64.' + #13#10 +
      'Please download the unified or Windows 11 installer package for ARM64 support.',
      mbCriticalError, MB_OK);
    Result := False;
    Exit;
  end;
#endif

#if !IncludeAmd64
  if not IsARM64 then
  begin
    MsgBox(
      'This installer package contains ARM64 binaries only and cannot be installed on AMD64.',
      mbCriticalError, MB_OK);
    Result := False;
    Exit;
  end;
#endif

  { Requirement 3: Warn about conflicting apps before staging }
  if not CheckConflictingSoftware() then
  begin
    Result := False;
    Exit;
  end;

  Result := True;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;

  if (CurPageID = wpReady) and IsWin10Amd64() then
  begin
    if not PromptWin10CertificateTrust() then
    begin
      MsgBox(
        'Installation cancelled. MagicTrackpad2ForWindows.cer was not trusted and no changes were made to your system.',
        mbInformation, MB_OK);
      Result := False;
      Exit;
    end;
    Win10CertApproved := True;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  CertPath: String;
begin
  if CurStep = ssPostInstall then
  begin
    if IsWin10Amd64() then
    begin
      if not Win10CertApproved then
      begin
        if not PromptWin10CertificateTrust() then
        begin
          MsgBox(
            'Driver installation skipped because MagicTrackpad2ForWindows.cer was not approved.',
            mbInformation, MB_OK);
          Exit;
        end;
        Win10CertApproved := True;
      end;

      WizardForm.StatusLabel.Caption := 'Installing Windows 10 self-signed driver certificate...';
      CertPath := ExpandConstant('{app}\Driver\MagicTrackpad2ForWindows.cer');
      if not InstallWin10Certificate(CertPath) then
        Exit;
    end;

    WizardForm.StatusLabel.Caption := 'Removing older Magic Trackpad 2 drivers from DriverStore...';
    RemoveExistingDrivers(True);

    WizardForm.StatusLabel.Caption := 'Installing Magic Trackpad 2 driver...';
    DriverInstallOk := InstallDriverPackage();
  end;
end;

function NeedRestart(): Boolean;
begin
  Result := DriverNeedsRestart;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    if SuppressibleMsgBox(
         'Do you also want to remove the Magic Trackpad 2 driver from the Windows DriverStore?',
         mbConfirmation, MB_YESNO, IDNO) = IDYES then
    begin
      RemoveExistingDrivers(False);
    end;
  end;
end;
