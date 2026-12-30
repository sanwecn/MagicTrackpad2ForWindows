# AGENTS.md

## Repository Overview

MagicTrackpad2ForWindows contains:
- `AmtPtpDeviceUsbUm/`: UMDF2 USB driver (`MagicTrackpad2PtpDevice.vcxproj`)
- `AmtPtpHidFilter/`: KMDF HID filter driver (`AmtPtpHidFilter.vcxproj`)
- `AmtPtpControlPanel.WinUI3/`: WinUI 3 Control Panel (`AmtPtpControlPanel.WinUI3.csproj`), published via `win-x64` and `win-arm64` profiles
- `build/build.ps1`: Shared PowerShell build, packaging, and signing entrypoint used by both local maintainer workflows and `.github/workflows/build.yml`
- `build/make.bat` and `build/make_win10.bat`: Thin compatibility wrappers delegating to `build/build.ps1`

## Prerequisites (Windows)

- Visual Studio 2022 with C++ desktop tools, `.NET desktop development` workload, and the `Windows Driver Kit` individual component
- .NET 8 SDK (for `AmtPtpControlPanel.WinUI3`)
- Run build commands from an **x64 Native Tools Command Prompt for VS 2022** or a PowerShell shell with MSBuild and .NET SDK on `PATH`

## Build, Signing, and Packaging Commands

All commands below are run from the repository root and stage artifacts into `result/` by default (override with `-OutputDir <path>`).

### 1. Local Unsigned Build

Restores NuGet packages, builds `Release` drivers for `x64` and `ARM64`, publishes `AmtPtpControlPanel.WinUI3` for `win-x64` and `win-arm64`, and stages binaries, INFs, and PDBs in `result/`:

```powershell
.\build\build.ps1
```

Pass `-SkipRestore` if NuGet packages are already restored in `packages\`.

### 2. CI-Parity Build (Unsigned + CAB Archives)

Matches `.github/workflows/build.yml`: builds drivers with API Validator disabled via MSBuild property (`/p:ApiValidator_Enable=false`, leaving `.vcxproj` files unmodified), publishes both WinUI 3 executables, and creates `result/drivers_x64.cab` and `result/drivers_arm64.cab`:

```powershell
.\build\build.ps1 -CreateCabs -DisableApiValidator
```

### 3. Local Signed Windows 11 Release

Builds all binaries, signs `result/AmtPtpControlPanel.WinUI3-amd64.exe` and `result/AmtPtpControlPanel.WinUI3-arm64.exe`, signs all four driver binaries, generates AMD64 and ARM64 `.cat` files via `inf2cat.exe`, and signs both catalogs:

```powershell
.\build\build.ps1 -Sign `
    -ControlPanelCertThumbprint "<CONTROL_PANEL_SHA1_THUMBPRINT>" `
    -DriverCertThumbprint "<DRIVER_SHA1_THUMBPRINT>" `
    -Inf2CatPath "C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x86\inf2cat.exe"
```

Thumbprints and `inf2cat.exe` can also be omitted to use auto-detection or interactive prompts. The compatibility wrapper forwards directly to this mode:

```bat
build\make.bat
```

### 4. Windows 10 AMD64 Repackaging

Combines a Windows 10 INF and certificate (`-Win10SourceDir`) with signed driver binaries and `AmtPtpControlPanel.WinUI3-amd64.exe` (`-SignedSourceDir`), generates `result/AMD64/AmtPtpDevice.cat`, and signs the catalog:

```powershell
.\build\build.ps1 -Win10 `
    -Win10SourceDir "C:\path\to\win10-inputs" `
    -SignedSourceDir "C:\path\to\signed-release" `
    -DriverCertThumbprint "<DRIVER_SHA1_THUMBPRINT>" `
    -OutputDir ".\result-win10"
```

Expected input layout:
- `<Win10SourceDir>\AMD64\AmtPtpDevice.inf`
- `<Win10SourceDir>\MagicTrackpad2ForWindows.cer`
- `<SignedSourceDir>\AmtPtpControlPanel.WinUI3-amd64.exe`
- `<SignedSourceDir>\AMD64\AmtPtpDeviceUsbUm.dll`
- `<SignedSourceDir>\AMD64\AmtPtpHidFilter.sys`

The compatibility wrapper forwards all arguments to `-Win10`:

```bat
build\make_win10.bat -Win10SourceDir "C:\path\to\win10-inputs" -SignedSourceDir "C:\path\to\signed-release"
```

## Guardrails

- Keep `build/build.ps1` compatible with both Windows PowerShell 5.1 and PowerShell 7+.
- Never hardcode certificate thumbprints, signing secrets, or dated local folder names in scripts.
- Never reference or package the legacy WinForms `AmtPtpControlPanel.exe`; always publish and stage `AmtPtpControlPanel.WinUI3`.
- Keep `-DisableApiValidator` opt-in via MSBuild properties so `.vcxproj` files stay clean in local working trees.
- Never recursively delete `-OutputDir` in `build/build.ps1`; always reject unsafe destinations (filesystem roots, repository root/ancestors, protected repo directories, overlapping inputs) and stage into a fresh owned temporary directory before publishing artifacts.
