# AGENTS.md

This repository builds the Magic Trackpad 2 Precision Touchpad Windows drivers (`AmtPtpDeviceUsbUm` and `AmtPtpHidFilter`) and the WinUI 3 Control Panel (`AmtPtpControlPanel.WinUI3`).

## Local Build Commands (Windows)

All commands below mirror `.github/workflows/build.yml` and assume a Windows environment with Visual Studio 2022 / MSBuild, `nuget`, `makecab`, `.NET 8 SDK`, and Git Bash available.

### 1. Restore Native Driver NuGet Packages

Restore the Windows SDK and WDK native NuGet packages (pinned in `AmtPtpDeviceUsbUm/packages.config` and `AmtPtpHidFilter/packages.config`) into the repository-root `packages` directory:

```powershell
nuget restore ./AmtPtpDeviceUsbUm/MagicTrackpad2PtpDevice.vcxproj -PackagesDirectory .\packages
nuget restore ./AmtPtpHidFilter/AmtPtpHidFilter.vcxproj -PackagesDirectory .\packages
```

### 2. Disable API Validator Override (Required to Match CI)

To match CI builds locally, inject `<ApiValidator_Enable>false</ApiValidator_Enable>` into both driver `.vcxproj` files before running `msbuild.exe`:

```bash
sed -i 's|</TimeStampServer>|</TimeStampServer><ApiValidator_Enable>false</ApiValidator_Enable>|g' ./AmtPtpDeviceUsbUm/MagicTrackpad2PtpDevice.vcxproj
sed -i 's|</TimeStampServer>|</TimeStampServer><ApiValidator_Enable>false</ApiValidator_Enable>|g' ./AmtPtpHidFilter/AmtPtpHidFilter.vcxproj
```

Revert those temporary `.vcxproj` edits before committing if you only applied them for a local build.

### 3. Build Driver Projects (`x64` and `ARM64`)

```bash
# x64
msbuild.exe ./AmtPtpDeviceUsbUm/MagicTrackpad2PtpDevice.vcxproj -p:Configuration=Release -p:Platform=x64
msbuild.exe ./AmtPtpHidFilter/AmtPtpHidFilter.vcxproj -p:Configuration=Release -p:Platform=x64

# ARM64
msbuild.exe ./AmtPtpDeviceUsbUm/MagicTrackpad2PtpDevice.vcxproj -p:Configuration=Release -p:Platform=ARM64
msbuild.exe ./AmtPtpHidFilter/AmtPtpHidFilter.vcxproj -p:Configuration=Release -p:Platform=ARM64
```

### 4. Package Driver CAB Files (`makecab`)

Generate the `.ddf` directive files and package `disk1/drivers_x64.cab` and `disk1/drivers_arm64.cab`:

```bash
# x64
echo -e '.OPTION EXPLICIT\n.Set CabinetFileCountThreshold=0\n.Set FolderFileCountThreshold=0\n.Set FolderSizeThreshold=0\n.Set MaxCabinetSize=0\n.Set MaxDiskFileCount=0\n.Set MaxDiskSize=0\n.Set CompressionType=MSZIP\n.Set Cabinet=on\n.Set Compress=on\n.Set CabinetNameTemplate=drivers_x64.cab\n.Set DestinationDir=AMD64\nbuild\\AmtPtpDevice_AMD64.inf\tAmtPtpDevice.inf\nAmtPtpDeviceUsbUm\\build\\AmtPtpDeviceUsbUm\\x64\\Release\\AmtPtpDeviceUsbUm.dll\nAmtPtpHidFilter\\build\\AmtPtpHidFilter\\x64\\Release\\AmtPtpHidFilter.sys\nAmtPtpDeviceUsbUm\\build\\AmtPtpDeviceUsbUm\\x64\\Release\\AmtPtpDeviceUsbUm.pdb\nAmtPtpHidFilter\\build\\AmtPtpHidFilter\\x64\\Release\\AmtPtpHidFilter.pdb\n' > x64.ddf
makecab -f x64.ddf

# ARM64
echo -e '.OPTION EXPLICIT\n.Set CabinetFileCountThreshold=0\n.Set FolderFileCountThreshold=0\n.Set FolderSizeThreshold=0\n.Set MaxCabinetSize=0\n.Set MaxDiskFileCount=0\n.Set MaxDiskSize=0\n.Set CompressionType=MSZIP\n.Set Cabinet=on\n.Set Compress=on\n.Set CabinetNameTemplate=drivers_arm64.cab\n.Set DestinationDir=ARM64\nbuild\\AmtPtpDevice_ARM64.inf\tAmtPtpDevice.inf\nAmtPtpDeviceUsbUm\\build\\AmtPtpDeviceUsbUm\\ARM64\\Release\\AmtPtpDeviceUsbUm.dll\nAmtPtpHidFilter\\build\\AmtPtpHidFilter\\ARM64\\Release\\AmtPtpHidFilter.sys\nAmtPtpDeviceUsbUm\\build\\AmtPtpDeviceUsbUm\\ARM64\\Release\\AmtPtpDeviceUsbUm.pdb\nAmtPtpHidFilter\\build\\AmtPtpHidFilter\\ARM64\\Release\\AmtPtpHidFilter.pdb\n' > arm64.ddf
makecab -f arm64.ddf
```

### 5. Publish WinUI 3 Control Panel (`win-x64` and `win-arm64`)

```bash
dotnet publish ./AmtPtpControlPanel.WinUI3/AmtPtpControlPanel.WinUI3.csproj -c Release -p:PublishProfile=win-x64
dotnet publish ./AmtPtpControlPanel.WinUI3/AmtPtpControlPanel.WinUI3.csproj -c Release -p:PublishProfile=win-arm64
```

Published executables are written to:
- `AmtPtpControlPanel.WinUI3/bin/publish/win-x64/AmtPtpControlPanel.WinUI3.exe`
- `AmtPtpControlPanel.WinUI3/bin/publish/win-arm64/AmtPtpControlPanel.WinUI3.exe`

## CI Workflow Overview (`.github/workflows/build.yml`)

- Triggered via `workflow_dispatch` on `windows-2022` (with a lightweight `ubuntu-latest` aggregation job).
- Runs three parallel build jobs (`source-tarball`, `build-drivers`, `build-control-panel`) with `fail-fast: false` on both matrices, followed by a `package-result` aggregation job (`needs: [build-drivers, build-control-panel]`).
- Caches native NuGet packages (`packages/`) keyed on `**/packages.config` and `.NET` NuGet packages (`~/.nuget/packages`) keyed per publish profile on `**/*.csproj`, with all GitHub Actions pinned to full commit SHAs.
- Uploads per-target artifacts (`source-code-<sha>`, `drivers-x64`, `drivers-arm64`, `control-panel-amd64`, `control-panel-arm64`) and aggregates the four build outputs into the combined `result` artifact (`drivers_x64.cab`, `drivers_arm64.cab`, `AmtPtpControlPanel.WinUI3-amd64.exe`, `AmtPtpControlPanel.WinUI3-arm64.exe`).
