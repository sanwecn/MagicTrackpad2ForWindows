//
// ConflictScanner.iss
// Pre-install conflict detection and Driver Store cleanup helpers for
// Magic Trackpad 2 for Windows (Inno Setup 6 Pascal Script).
//
// Detects:
//   - Installed conflicting applications via Windows Uninstall registry keys
//     (Magic Utilities, Trackpad++)
//   - Active/registered conflicting Windows services
//     (Magic Utilities, Trackpad++)
//   - Conflicting or stale Driver Store packages via `pnputil /enum-drivers`
//     (Magic Utilities, Trackpad++, imbushuo, older AmtPtpDevice.inf,
//      and the official 2021 Apple trackpad driver)
//

type
  TConflictApp = record
    DisplayName: string;
    Vendor: string;
    UninstallString: string;
    QuietUninstallString: string;
    Source: string;
  end;

  TStaleDriver = record
    PublishedName: string;
    OriginalName: string;
    ProviderName: string;
    ClassName: string;
    ClassGuid: string;
    DriverVersion: string;
    ConflictReason: string;
    IsBlocking: Boolean;
  end;

var
  DetectedConflictApps: array of TConflictApp;
  DetectedConflictServices: array of string;
  DetectedStaleDrivers: array of TStaleDriver;

function ContainsText(const Haystack, Needle: string): Boolean;
begin
  Result := Pos(AnsiLowercase(Needle), AnsiLowercase(Haystack)) > 0;
end;

function StartsWithText(const S, Prefix: string): Boolean;
var
  LowerS, LowerPrefix: string;
begin
  LowerS := AnsiLowercase(Trim(S));
  LowerPrefix := AnsiLowercase(Prefix);
  Result := (Length(LowerS) >= Length(LowerPrefix)) and
            (Copy(LowerS, 1, Length(LowerPrefix)) = LowerPrefix);
end;

function EndsWithText(const S, Suffix: string): Boolean;
var
  LowerS, LowerSuffix: string;
  StartIdx: Integer;
begin
  LowerS := AnsiLowercase(Trim(S));
  LowerSuffix := AnsiLowercase(Suffix);
  if Length(LowerS) < Length(LowerSuffix) then
  begin
    Result := False;
    Exit;
  end;
  StartIdx := Length(LowerS) - Length(LowerSuffix) + 1;
  Result := Copy(LowerS, StartIdx, Length(LowerSuffix)) = LowerSuffix;
end;

function IsAllDigits(const S: string): Boolean;
var
  I: Integer;
  Ch: Char;
begin
  if Length(S) = 0 then
  begin
    Result := False;
    Exit;
  end;
  Result := True;
  for I := 1 to Length(S) do
  begin
    Ch := S[I];
    if (Ch < '0') or (Ch > '9') then
    begin
      Result := False;
      Exit;
    end;
  end;
end;

function IsOemInfName(const Value: string): Boolean;
var
  V, NumPart: string;
begin
  V := AnsiLowercase(Trim(Value));
  if (Length(V) > 7) and (Copy(V, 1, 3) = 'oem') and (Copy(V, Length(V) - 3, 4) = '.inf') then
  begin
    NumPart := Copy(V, 4, Length(V) - 7);
    Result := IsAllDigits(NumPart);
  end
  else
    Result := False;
end;

function IsGuidLike(const Value: string): Boolean;
var
  V: string;
begin
  V := Trim(Value);
  Result := (Length(V) = 38) and (V[1] = '{') and (V[38] = '}') and
            (V[10] = '-') and (V[15] = '-') and (V[20] = '-') and (V[25] = '-');
end;

function SplitKeyValue(const Line: string; var Key, Value: string): Boolean;
var
  ColonPos: Integer;
begin
  ColonPos := Pos(':', Line);
  if ColonPos > 0 then
  begin
    Key := Trim(Copy(Line, 1, ColonPos - 1));
    Value := Trim(Copy(Line, ColonPos + 1, Length(Line) - ColonPos));
    Result := True;
  end
  else
  begin
    Key := '';
    Value := '';
    Result := False;
  end;
end;

function RunCommandCaptureOutput(const CommandLine, OutputFile: string; var ExitCode: Integer): Boolean;
var
  CmdExe, Params: string;
  OldRedir: Boolean;
begin
  CmdExe := ExpandConstant('{sys}\cmd.exe');
  Params := '/C "chcp 65001 >nul 2>&1 & ' + CommandLine + ' > "' + OutputFile + '" 2>&1"';
  OldRedir := EnableFsRedirection(False);
  try
    Result := Exec(CmdExe, Params, '', SW_HIDE, ewWaitUntilTerminated, ExitCode);
  finally
    EnableFsRedirection(OldRedir);
  end;
end;

function RunPnpUtil(const Args, OutputFile: string; var ExitCode: Integer): Boolean;
var
  PnpUtilPath: string;
begin
  PnpUtilPath := ExpandConstant('{sys}\pnputil.exe');
  Result := RunCommandCaptureOutput('"' + PnpUtilPath + '" ' + Args, OutputFile, ExitCode);
end;

function LoadFileAsText(const FileName: string): string;
var
  Lines: TArrayOfString;
  I: Integer;
begin
  Result := '';
  if LoadStringsFromFile(FileName, Lines) then
  begin
    for I := 0 to GetArrayLength(Lines) - 1 do
    begin
      if Result <> '' then
        Result := Result + #13#10;
      Result := Result + Lines[I];
    end;
  end;
end;

procedure AddConflictApp(const DisplayName, Vendor, UninstallStr, QuietUninstallStr, Source: string);
var
  I, Len: Integer;
begin
  Len := GetArrayLength(DetectedConflictApps);
  for I := 0 to Len - 1 do
  begin
    if (AnsiLowercase(DetectedConflictApps[I].DisplayName) = AnsiLowercase(DisplayName)) and
       (AnsiLowercase(DetectedConflictApps[I].Vendor) = AnsiLowercase(Vendor)) then
      Exit;
  end;

  SetArrayLength(DetectedConflictApps, Len + 1);
  DetectedConflictApps[Len].DisplayName := DisplayName;
  DetectedConflictApps[Len].Vendor := Vendor;
  DetectedConflictApps[Len].UninstallString := UninstallStr;
  DetectedConflictApps[Len].QuietUninstallString := QuietUninstallStr;
  DetectedConflictApps[Len].Source := Source;
end;

procedure AddConflictService(const ServiceDesc: string);
var
  I, Len: Integer;
begin
  Len := GetArrayLength(DetectedConflictServices);
  for I := 0 to Len - 1 do
  begin
    if AnsiLowercase(DetectedConflictServices[I]) = AnsiLowercase(ServiceDesc) then
      Exit;
  end;
  SetArrayLength(DetectedConflictServices, Len + 1);
  DetectedConflictServices[Len] := ServiceDesc;
end;

procedure AddStaleDriver(const Driver: TStaleDriver);
var
  I, Len: Integer;
begin
  Len := GetArrayLength(DetectedStaleDrivers);
  for I := 0 to Len - 1 do
  begin
    if AnsiLowercase(DetectedStaleDrivers[I].PublishedName) = AnsiLowercase(Driver.PublishedName) then
      Exit;
  end;
  SetArrayLength(DetectedStaleDrivers, Len + 1);
  DetectedStaleDrivers[Len] := Driver;
end;

function ClassifyConflictAppVendor(const DisplayName, Publisher, SubKeyName: string): string;
begin
  Result := '';
  if ContainsText(DisplayName, 'Magic Utilities') or
     ContainsText(Publisher, 'Magic Utilities') or
     ContainsText(SubKeyName, 'Magic Utilities') or
     ContainsText(SubKeyName, 'MagicUtilities') then
  begin
    Result := 'Magic Utilities';
    Exit;
  end;

  if ContainsText(DisplayName, 'Trackpad++') or
     ContainsText(DisplayName, 'TrackpadPlusPlus') or
     ContainsText(Publisher, 'Trackpad++') or
     ContainsText(SubKeyName, 'Trackpad++') or
     ContainsText(SubKeyName, 'TrackpadPlusPlus') then
  begin
    Result := 'Trackpad++';
    Exit;
  end;
end;

procedure ScanUninstallRegistryRoot(const RootKey: Integer; const RootLabel: string);
const
  UninstallPath = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall';
var
  SubKeys: TArrayOfString;
  I: Integer;
  FullSubKey, DisplayName, Publisher, UninstallStr, QuietUninstallStr, Vendor: string;
begin
  if not RegGetSubkeyNames(RootKey, UninstallPath, SubKeys) then
    Exit;

  for I := 0 to GetArrayLength(SubKeys) - 1 do
  begin
    FullSubKey := UninstallPath + '\' + SubKeys[I];
    DisplayName := '';
    Publisher := '';
    UninstallStr := '';
    QuietUninstallStr := '';

    RegQueryStringValue(RootKey, FullSubKey, 'DisplayName', DisplayName);
    RegQueryStringValue(RootKey, FullSubKey, 'Publisher', Publisher);
    RegQueryStringValue(RootKey, FullSubKey, 'UninstallString', UninstallStr);
    RegQueryStringValue(RootKey, FullSubKey, 'QuietUninstallString', QuietUninstallStr);

    Vendor := ClassifyConflictAppVendor(DisplayName, Publisher, SubKeys[I]);
    if Vendor <> '' then
    begin
      if DisplayName = '' then
        DisplayName := SubKeys[I];
      AddConflictApp(DisplayName, Vendor, UninstallStr, QuietUninstallStr, RootLabel);
    end;
  end;
end;

procedure ScanConflictingServices();
const
  ServicesPath = 'SYSTEM\CurrentControlSet\Services';
var
  SubKeys: TArrayOfString;
  I: Integer;
  KeyName, FullKey, DisplayName, ImagePath, Description, Combined: string;
begin
  if not RegGetSubkeyNames(HKLM64, ServicesPath, SubKeys) then
    Exit;

  for I := 0 to GetArrayLength(SubKeys) - 1 do
  begin
    KeyName := SubKeys[I];
    FullKey := ServicesPath + '\' + KeyName;
    DisplayName := '';
    ImagePath := '';
    Description := '';

    RegQueryStringValue(HKLM64, FullKey, 'DisplayName', DisplayName);
    RegQueryStringValue(HKLM64, FullKey, 'ImagePath', ImagePath);
    RegQueryStringValue(HKLM64, FullKey, 'Description', Description);

    Combined := KeyName + ' ' + DisplayName + ' ' + ImagePath + ' ' + Description;

    if ContainsText(Combined, 'Magic Utilities') or
       ContainsText(Combined, 'MagicUtilities') or
       ContainsText(KeyName, 'MUBTService') or
       ContainsText(KeyName, 'MagicTrackpadService') then
    begin
      if DisplayName <> '' then
        AddConflictService('Magic Utilities service: ' + KeyName + ' (' + DisplayName + ')')
      else
        AddConflictService('Magic Utilities service: ' + KeyName);
    end
    else if ContainsText(Combined, 'Trackpad++') or
            ContainsText(Combined, 'TrackpadPlusPlus') then
    begin
      if DisplayName <> '' then
        AddConflictService('Trackpad++ service: ' + KeyName + ' (' + DisplayName + ')')
      else
        AddConflictService('Trackpad++ service: ' + KeyName);
    end;
  end;
end;

procedure ClassifyAndRecordDriver(var Drv: TStaleDriver);
var
  OrigLower, ProvLower, GuidLower: string;
begin
  if Drv.PublishedName = '' then
    Exit;

  OrigLower := AnsiLowercase(Trim(Drv.OriginalName));
  ProvLower := AnsiLowercase(Trim(Drv.ProviderName));
  GuidLower := AnsiLowercase(Trim(Drv.ClassGuid));

  // 1. Magic Utilities driver (blocking)
  if ContainsText(ProvLower, 'magic utilities') or
     ContainsText(ProvLower, 'magicutilities') or
     ContainsText(OrigLower, 'magicutilities') or
     ContainsText(OrigLower, 'magic_utilities') then
  begin
    Drv.ConflictReason := 'Magic Utilities driver (causes BSOD / HID conflict)';
    Drv.IsBlocking := True;
    AddStaleDriver(Drv);
    Exit;
  end;

  // 2. Trackpad++ driver (blocking)
  if ContainsText(ProvLower, 'trackpad++') or
     ContainsText(ProvLower, 'trackpadplusplus') or
     ContainsText(OrigLower, 'trackpad++') or
     ContainsText(OrigLower, 'trackpadplusplus') then
  begin
    Drv.ConflictReason := 'Trackpad++ driver (conflicts with Magic Trackpad 2 driver)';
    Drv.IsBlocking := True;
    AddStaleDriver(Drv);
    Exit;
  end;

  // 3. imbushuo or previous MagicTrackpad2ForWindows (AmtPtpDevice.inf) driver
  if (OrigLower = 'amtptpdevice.inf') or
     (OrigLower = 'amtptpdevicekm.inf') or
     (OrigLower = 'amtptpdeviceusbkm.inf') or
     (OrigLower = 'amtptpdevicespi.inf') or
     (OrigLower = 'amtptpdevicespikm.inf') or
     (OrigLower = 'amtptphidfilter.inf') or
     ContainsText(ProvLower, 'bingxing wang') or
     ContainsText(ProvLower, 'imbushuo') or
     ContainsText(ProvLower, 'vito plantamura') then
  begin
    if ContainsText(ProvLower, 'vito plantamura') then
      Drv.ConflictReason := 'Previous MagicTrackpad2ForWindows driver (AmtPtpDevice.inf)'
    else
      Drv.ConflictReason := 'Previous imbushuo mac-precision-touchpad driver';
    Drv.IsBlocking := False;
    AddStaleDriver(Drv);
    Exit;
  end;

  // 4. Official 2021 Apple Precision Trackpad / Boot Camp trackpad driver
  if StartsWithText(OrigLower, 'appleprecisiontrackpad') or
     StartsWithText(OrigLower, 'applemtp') or
     StartsWithText(OrigLower, 'appletrackpad') or
     StartsWithText(OrigLower, 'keymagictrackpad') or
     StartsWithText(OrigLower, 'applebttrackpad') or
     (ContainsText(ProvLower, 'apple') and
      ((GuidLower = '{745a17a0-74d3-11d0-b6fe-00a0c90f57da}') or
       (GuidLower = '{4d36e96f-e325-11ce-bfc1-08002be10318}')) and
      (ContainsText(OrigLower, 'trackpad') or ContainsText(OrigLower, 'mtp') or ContainsText(OrigLower, 'ptp'))) then
  begin
    Drv.ConflictReason := 'Official 2021 Apple / Boot Camp trackpad driver';
    Drv.IsBlocking := False;
    AddStaleDriver(Drv);
    Exit;
  end;
end;

procedure ResetDriverRecord(var Drv: TStaleDriver);
begin
  Drv.PublishedName := '';
  Drv.OriginalName := '';
  Drv.ProviderName := '';
  Drv.ClassName := '';
  Drv.ClassGuid := '';
  Drv.DriverVersion := '';
  Drv.ConflictReason := '';
  Drv.IsBlocking := False;
end;

procedure ScanDriverStore();
var
  OutFile: string;
  ExitCode, I, FieldIndex: Integer;
  Lines: TArrayOfString;
  Line, Key, Value: string;
  Current: TStaleDriver;
begin
  OutFile := ExpandConstant('{tmp}\pnputil_enum_drivers.txt');
  DeleteFile(OutFile);

  if not RunPnpUtil('/enum-drivers', OutFile, ExitCode) then
  begin
    Log('Failed to execute pnputil /enum-drivers');
    Exit;
  end;

  if not LoadStringsFromFile(OutFile, Lines) then
    Exit;

  ResetDriverRecord(Current);
  FieldIndex := 0;

  for I := 0 to GetArrayLength(Lines) - 1 do
  begin
    Line := Trim(Lines[I]);
    if Line = '' then
    begin
      if Current.PublishedName <> '' then
      begin
        ClassifyAndRecordDriver(Current);
        ResetDriverRecord(Current);
      end;
      FieldIndex := 0;
      Continue;
    end;

    if not SplitKeyValue(Line, Key, Value) then
      Continue;

    // Match by value pattern first (locale-independent), then English label, then positional order.
    if IsOemInfName(Value) then
    begin
      if Current.PublishedName <> '' then
      begin
        ClassifyAndRecordDriver(Current);
        ResetDriverRecord(Current);
      end;
      Current.PublishedName := Value;
      FieldIndex := 1;
    end
    else if Current.PublishedName <> '' then
    begin
      FieldIndex := FieldIndex + 1;
      if EndsWithText(Value, '.inf') and (Current.OriginalName = '') then
        Current.OriginalName := Value
      else if IsGuidLike(Value) then
        Current.ClassGuid := Value
      else if ContainsText(Key, 'Provider Name') then
        Current.ProviderName := Value
      else if ContainsText(Key, 'Class Name') then
        Current.ClassName := Value
      else if ContainsText(Key, 'Driver Version') then
        Current.DriverVersion := Value
      else if (FieldIndex = 2) and (Current.OriginalName = '') then
        Current.OriginalName := Value
      else if (FieldIndex = 3) and (Current.ProviderName = '') then
        Current.ProviderName := Value
      else if (FieldIndex = 4) and (Current.ClassName = '') then
        Current.ClassName := Value
      else if (FieldIndex = 6) and (Current.DriverVersion = '') then
        Current.DriverVersion := Value;
    end;
  end;

  if Current.PublishedName <> '' then
    ClassifyAndRecordDriver(Current);
end;

procedure RunFullConflictScan();
begin
  SetArrayLength(DetectedConflictApps, 0);
  SetArrayLength(DetectedConflictServices, 0);
  SetArrayLength(DetectedStaleDrivers, 0);

  ScanUninstallRegistryRoot(HKLM64, 'HKLM (64-bit)');
  ScanUninstallRegistryRoot(HKLM32, 'HKLM (32-bit)');
  ScanUninstallRegistryRoot(HKCU64, 'HKCU (64-bit)');
  ScanUninstallRegistryRoot(HKCU32, 'HKCU (32-bit)');
  ScanConflictingServices();
  ScanDriverStore();
end;

function HasBlockingConflicts(): Boolean;
var
  I: Integer;
begin
  if (GetArrayLength(DetectedConflictApps) > 0) or
     (GetArrayLength(DetectedConflictServices) > 0) then
  begin
    Result := True;
    Exit;
  end;

  for I := 0 to GetArrayLength(DetectedStaleDrivers) - 1 do
  begin
    if DetectedStaleDrivers[I].IsBlocking then
    begin
      Result := True;
      Exit;
    end;
  end;

  Result := False;
end;

function HasNonBlockingStaleDrivers(): Boolean;
var
  I: Integer;
begin
  for I := 0 to GetArrayLength(DetectedStaleDrivers) - 1 do
  begin
    if not DetectedStaleDrivers[I].IsBlocking then
    begin
      Result := True;
      Exit;
    end;
  end;
  Result := False;
end;

function GetBlockingConflictSummary(): string;
var
  I: Integer;
begin
  Result := '';
  for I := 0 to GetArrayLength(DetectedConflictApps) - 1 do
    Result := Result + ' - Application: ' + DetectedConflictApps[I].DisplayName + ' (' + DetectedConflictApps[I].Vendor + ')' + #13#10;
  for I := 0 to GetArrayLength(DetectedConflictServices) - 1 do
    Result := Result + ' - Service: ' + DetectedConflictServices[I] + #13#10;
  for I := 0 to GetArrayLength(DetectedStaleDrivers) - 1 do
  begin
    if DetectedStaleDrivers[I].IsBlocking then
      Result := Result + ' - Driver: ' + DetectedStaleDrivers[I].PublishedName + ' (' + DetectedStaleDrivers[I].OriginalName + ' - ' + DetectedStaleDrivers[I].ConflictReason + ')' + #13#10;
  end;
end;

procedure ParseCommandLine(const CmdLine: string; var ExePath, Params: string);
var
  Trimmed: string;
  QuoteEnd, SpacePos: Integer;
begin
  Trimmed := Trim(CmdLine);
  ExePath := '';
  Params := '';

  if Trimmed = '' then
    Exit;

  if Trimmed[1] = '"' then
  begin
    Delete(Trimmed, 1, 1);
    QuoteEnd := Pos('"', Trimmed);
    if QuoteEnd > 0 then
    begin
      ExePath := Copy(Trimmed, 1, QuoteEnd - 1);
      Params := Trim(Copy(Trimmed, QuoteEnd + 1, Length(Trimmed) - QuoteEnd));
    end
    else
      ExePath := Trimmed;
  end
  else
  begin
    SpacePos := Pos(' ', Trimmed);
    if SpacePos > 0 then
    begin
      ExePath := Copy(Trimmed, 1, SpacePos - 1);
      Params := Trim(Copy(Trimmed, SpacePos + 1, Length(Trimmed) - SpacePos));
    end
    else
      ExePath := Trimmed;
  end;
end;

function LaunchVendorUninstaller(const App: TConflictApp; var ErrorMsg: string): Boolean;
var
  ExePath, Params, CmdLine: string;
  ExitCode: Integer;
  OldRedir: Boolean;
begin
  Result := False;
  ErrorMsg := '';
  CmdLine := Trim(App.UninstallString);

  if CmdLine = '' then
  begin
    ErrorMsg := 'No uninstaller command was found in the registry for ' + App.DisplayName +
                '. Please uninstall it from Windows Settings > Apps > Installed apps, then click Re-scan.';
    Exit;
  end;

  ParseCommandLine(CmdLine, ExePath, Params);

  // Convert msiexec /I to /X so the vendor MSI runs in interactive uninstall mode
  if ContainsText(ExePath, 'msiexec') and ContainsText(Params, '/I') then
    StringChangeEx(Params, '/I', '/X', True);

  OldRedir := EnableFsRedirection(False);
  try
    if Exec(ExePath, Params, '', SW_SHOWNORMAL, ewWaitUntilTerminated, ExitCode) then
      Result := True
    else
      ErrorMsg := 'Could not launch vendor uninstaller (' + ExePath + '). Please uninstall ' +
                  App.DisplayName + ' via Windows Settings > Apps, then click Re-scan.';
  finally
    EnableFsRedirection(OldRedir);
  end;
end;

function DeleteDriverPackage(const PublishedName: string; var OutputText: string; var ExitCode: Integer): Boolean;
var
  OutFile: string;
begin
  OutFile := ExpandConstant('{tmp}\pnputil_delete_' + PublishedName + '.txt');
  DeleteFile(OutFile);
  Result := RunPnpUtil('/delete-driver ' + PublishedName + ' /uninstall /force', OutFile, ExitCode);
  OutputText := LoadFileAsText(OutFile);
  Result := Result and (ExitCode = 0);
end;

function FindInstalledAmtPtpOemInfs(): TArrayOfString;
var
  I, Count: Integer;
begin
  SetArrayLength(DetectedStaleDrivers, 0);
  ScanDriverStore();
  Count := 0;
  SetArrayLength(Result, 0);
  for I := 0 to GetArrayLength(DetectedStaleDrivers) - 1 do
  begin
    if (AnsiLowercase(Trim(DetectedStaleDrivers[I].OriginalName)) = 'amtptpdevice.inf') and
       ContainsText(DetectedStaleDrivers[I].ProviderName, 'Vito Plantamura') then
    begin
      SetArrayLength(Result, Count + 1);
      Result[Count] := DetectedStaleDrivers[I].PublishedName;
      Count := Count + 1;
    end;
  end;
end;
