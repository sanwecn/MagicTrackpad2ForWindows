# Agent and Contributor Build Instructions

## Local Driver Build Verification (Windows)

Both drivers (`AmtPtpDeviceUsbUm` and `AmtPtpHidFilter`) target `Universal` Windows drivers and consume the pinned Windows SDK and WDK NuGet packages (`10.0.26100.6584`).

### 1. Restore NuGet Packages

Run from the repository root (matching `.github/workflows/build.yml`):

```powershell
nuget restore ./AmtPtpDeviceUsbUm/MagicTrackpad2PtpDevice.vcxproj -PackagesDirectory .\packages
nuget restore ./AmtPtpHidFilter/AmtPtpHidFilter.vcxproj -PackagesDirectory .\packages
```

### 2. Build Both Drivers with MSBuild

Run from a Visual Studio Developer Command Prompt (or after setting up MSBuild) at the repository root:

```powershell
msbuild.exe ./AmtPtpDeviceUsbUm/MagicTrackpad2PtpDevice.vcxproj -p:Configuration=Release -p:Platform=x64
msbuild.exe ./AmtPtpHidFilter/AmtPtpHidFilter.vcxproj -p:Configuration=Release -p:Platform=x64
msbuild.exe ./AmtPtpDeviceUsbUm/MagicTrackpad2PtpDevice.vcxproj -p:Configuration=Release -p:Platform=ARM64
msbuild.exe ./AmtPtpHidFilter/AmtPtpHidFilter.vcxproj -p:Configuration=Release -p:Platform=ARM64
```

### ApiValidator Requirement

`ApiValidator_Enable` **must remain enabled** (its default state in both `.vcxproj` files) during both local and CI driver builds. Do not disable `ApiValidator_Enable` via MSBuild properties or `.vcxproj` edits; if ApiValidator reports a Universal DDI violation, replace the non-Universal API call or library dependency with a Universal-compliant equivalent so local and CI builds remain consistent.
