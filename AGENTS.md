# AGENTS.md

Guidance for contributors and coding agents building, linting, and verifying `MagicTrackpad2ForWindows`.

## Repository Components

- `AmtPtpDeviceUsbUm/MagicTrackpad2PtpDevice.vcxproj` — User-Mode Driver Framework (UMDF 2) USB driver (`AmtPtpDeviceUsbUm.dll`) for x64 and ARM64.
- `AmtPtpHidFilter/AmtPtpHidFilter.vcxproj` — Kernel-Mode Driver Framework (KMDF) HID filter driver (`AmtPtpHidFilter.sys`) for x64 and ARM64.
- `AmtPtpControlPanel.WinUI3/AmtPtpControlPanel.WinUI3.csproj` — WinUI 3 Control Panel application (`net8.0-windows10.0.19041.0`) published for `win-x64` and `win-arm64`.
- `build/` — INF template (`AmtPtpDevice.inf.in`), standalone generator/validator (`generate_inf.ps1`), test script (`test_generate_inf.ps1`), and synced pre-build manifests (`AmtPtpDevice_AMD64.inf`, `AmtPtpDevice_ARM64.inf`) used for CI, local builds (`make.bat`), and pre-build `DriverVer`/hardware-ID consumers.

## Local Windows Build Prerequisites

CI builds run on `windows-2022` (`.github/workflows/build.yml`). To build locally on Windows, install:

1. **Windows 10 / 11** (or Windows Server 2022).
2. **Visual Studio 2022** with:
   - *Desktop development with C++* workload (including MSVC x64 and ARM64 build tools and Spectre-mitigated libraries).
   - **64-bit MSBuild** (`msbuild.exe` from `MSBuild\Current\Bin\amd64`, e.g. via *x64 Native Tools Command Prompt for VS 2022*) available on `PATH`. Running 32-bit MSBuild under WOW64 sets `PROCESSOR_ARCHITECTURE=x86`, causing WDK `10.0.26100.6584` `ApiValidator` to look for a non-existent `bin\10.0.26100.0\x86\ApiValidator.exe`.
   - Windows Driver Kit (WDK) / Windows SDK C++ NuGet packages (`10.0.26100.6584`) are restored into `.\packages` by `nuget restore`.
3. **NuGet CLI** (`nuget`) available on `PATH`.
4. **.NET 8 SDK** (`dotnet`) with Windows App SDK / WinUI 3 support targeting `net8.0-windows10.0.19041.0`.
5. **Git Bash** (optional, if running the exact bash commands from CI) and **`makecab`** (built into Windows) for CAB packaging.

## Local Build Commands (Matching CI)

Run these commands from the repository root.

### 1. Restore Native Driver NuGet Packages

Restore the Windows SDK and WDK native NuGet packages (pinned in `AmtPtpDeviceUsbUm/packages.config` and `AmtPtpHidFilter/packages.config`) into the repository-root `packages` directory:

```powershell
nuget restore ./AmtPtpDeviceUsbUm/MagicTrackpad2PtpDevice.vcxproj -PackagesDirectory .\packages
nuget restore ./AmtPtpHidFilter/AmtPtpHidFilter.vcxproj -PackagesDirectory .\packages
```

### 2. Generate and Validate Driver INF Files (Standalone / Diagnostics)

To generate and validate `build/result/AMD64/AmtPtpDevice.inf` and `build/result/ARM64/AmtPtpDevice.inf` from `build/AmtPtpDevice.inf.in` (verifying full template expansion modulo line endings, architecture sections, matching `DriverVer`, and no unexpanded `@...@` tokens) without running MSBuild or signing:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build/generate_inf.ps1
```

Additional modes:
- `-ValidateOnly` validates existing generated INF files without rewriting them.
- `-OutputDir <path>` targets a custom directory.
- `-Flat` regenerates (or with `-ValidateOnly`, validates) the checked-in `build/AmtPtpDevice_AMD64.inf` and `build/AmtPtpDevice_ARM64.inf` copies used by pre-build `DriverVer`/hardware-ID consumers.
- Run `powershell -NoProfile -ExecutionPolicy Bypass -File build/test_generate_inf.ps1` and `pwsh -NoProfile -File build/test_generate_inf.ps1` to execute positive, line-ending, and negative drift tests under both Windows PowerShell and PowerShell 7+.

### 3. Build Drivers (MSBuild — Release, x64 and ARM64)

Run the exact MSBuild commands used in `.github/workflows/build.yml`:

```bash
# x64
msbuild.exe ./AmtPtpDeviceUsbUm/MagicTrackpad2PtpDevice.vcxproj -p:Configuration=Release -p:Platform=x64
msbuild.exe ./AmtPtpHidFilter/AmtPtpHidFilter.vcxproj -p:Configuration=Release -p:Platform=x64

# ARM64
msbuild.exe ./AmtPtpDeviceUsbUm/MagicTrackpad2PtpDevice.vcxproj -p:Configuration=Release -p:Platform=ARM64
msbuild.exe ./AmtPtpHidFilter/AmtPtpHidFilter.vcxproj -p:Configuration=Release -p:Platform=ARM64
```

`ApiValidator_Enable` **must remain enabled** (its default state in both `.vcxproj` files) during both local and CI driver builds. Do not disable `ApiValidator_Enable` via MSBuild properties or `.vcxproj` edits; if ApiValidator reports a Universal DDI violation, replace the non-Universal API call or library dependency with a Universal-compliant equivalent so local and CI builds remain consistent.

### 4. Package Driver CAB Files (`makecab`)

After generating `build/result/{AMD64,ARM64}/AmtPtpDevice.inf` (Step 2), generate the `.ddf` directive files and package `disk1/drivers_x64.cab` and `disk1/drivers_arm64.cab`:

```bash
# x64
echo -e '.OPTION EXPLICIT\n.Set CabinetFileCountThreshold=0\n.Set FolderFileCountThreshold=0\n.Set FolderSizeThreshold=0\n.Set MaxCabinetSize=0\n.Set MaxDiskFileCount=0\n.Set MaxDiskSize=0\n.Set CompressionType=MSZIP\n.Set Cabinet=on\n.Set Compress=on\n.Set CabinetNameTemplate=drivers_x64.cab\n.Set DestinationDir=AMD64\nbuild\\result\\AMD64\\AmtPtpDevice.inf\tAmtPtpDevice.inf\nAmtPtpDeviceUsbUm\\build\\AmtPtpDeviceUsbUm\\x64\\Release\\AmtPtpDeviceUsbUm.dll\nAmtPtpHidFilter\\build\\AmtPtpHidFilter\\x64\\Release\\AmtPtpHidFilter.sys\nAmtPtpDeviceUsbUm\\build\\AmtPtpDeviceUsbUm\\x64\\Release\\AmtPtpDeviceUsbUm.pdb\nAmtPtpHidFilter\\build\\AmtPtpHidFilter\\x64\\Release\\AmtPtpHidFilter.pdb\n' > x64.ddf
makecab -f x64.ddf

# ARM64
echo -e '.OPTION EXPLICIT\n.Set CabinetFileCountThreshold=0\n.Set FolderFileCountThreshold=0\n.Set FolderSizeThreshold=0\n.Set MaxCabinetSize=0\n.Set MaxDiskFileCount=0\n.Set MaxDiskSize=0\n.Set CompressionType=MSZIP\n.Set Cabinet=on\n.Set Compress=on\n.Set CabinetNameTemplate=drivers_arm64.cab\n.Set DestinationDir=ARM64\nbuild\\result\\ARM64\\AmtPtpDevice.inf\tAmtPtpDevice.inf\nAmtPtpDeviceUsbUm\\build\\AmtPtpDeviceUsbUm\\ARM64\\Release\\AmtPtpDeviceUsbUm.dll\nAmtPtpHidFilter\\build\\AmtPtpHidFilter\\ARM64\\Release\\AmtPtpHidFilter.sys\nAmtPtpDeviceUsbUm\\build\\AmtPtpDeviceUsbUm\\ARM64\\Release\\AmtPtpDeviceUsbUm.pdb\nAmtPtpHidFilter\\build\\AmtPtpHidFilter\\ARM64\\Release\\AmtPtpHidFilter.pdb\n' > arm64.ddf
makecab -f arm64.ddf
```

### 5. Publish WinUI 3 Control Panel (`dotnet publish`)

```bash
dotnet publish ./AmtPtpControlPanel.WinUI3/AmtPtpControlPanel.WinUI3.csproj -c Release -p:PublishProfile=win-x64
dotnet publish ./AmtPtpControlPanel.WinUI3/AmtPtpControlPanel.WinUI3.csproj -c Release -p:PublishProfile=win-arm64
```

Published executables are written to:
- `AmtPtpControlPanel.WinUI3/bin/publish/win-x64/AmtPtpControlPanel.WinUI3.exe`
- `AmtPtpControlPanel.WinUI3/bin/publish/win-arm64/AmtPtpControlPanel.WinUI3.exe`

## Lint and Formatting Checks

This repository enforces lightweight formatting and lint checks locally via `pre-commit` and in CI via `.github/workflows/lint.yml`.

### Local Setup

Install `pre-commit` and enable the git hooks once per clone:

```bash
python -m pip install pre-commit==4.7.0
pre-commit install
```

### Running Checks

Run the exact checks enforced by `.github/workflows/lint.yml` before committing or opening a pull request:

```bash
pre-commit run --all-files
dotnet format whitespace --folder AmtPtpControlPanel.WinUI3 --verify-no-changes
```

### Notes

- **Python (`tools/*.py`)**: Validated by `ruff-check` using `ruff.toml` (`E`, `F`, `W` rules). To inspect or auto-fix locally, run `ruff check tools`.
- **WinUI 3 C# (`AmtPtpControlPanel.WinUI3`)**: Use `dotnet format whitespace --folder` on Linux rather than a full MSBuild-backed `dotnet format`, because the project targets `net8.0-windows10.0.19041.0` with WinUI 3 build tools that require Windows.
- **Legacy C driver and WinForms files**: `trailing-whitespace` and `end-of-file-fixer` exclude `AmtPtpDeviceUsbUm/`, `AmtPtpHidFilter/`, and `AmtPtpControlPanel/` to avoid bulk reformatting that would obscure `git blame` on upstream C code and designer-generated files. XML syntax validation (`check-xml`) still applies to all XML/project files across the repository.

## CI Workflow Behavior

`.github/workflows/build.yml` (`Build Driver Package and Control Panel`):

- **Triggers**: `pull_request` targeting `master`, `push` to `master`, and manual `workflow_dispatch`.
- **Concurrency**: Keyed by workflow, event name, and pull request number (or ref), keeping `pull_request`, `push`, and `workflow_dispatch` in separate concurrency groups. Superseded in-progress `pull_request` runs are cancelled automatically, while `push` and `workflow_dispatch` runs use `cancel-in-progress: false` and cannot displace each other's queued builds.
- **INF Generation & Validation**: Runs `build/generate_inf.ps1`, `build/generate_inf.ps1 -Flat -ValidateOnly`, and `build/test_generate_inf.ps1` under both Windows PowerShell (`powershell`) and PowerShell 7 (`pwsh`) before MSBuild and CAB packaging in both `build-drivers` matrix jobs (`x64` and `ARM64`).
- **Parallel Compilation & Caching**: Runs `build-drivers` (`x64`, `ARM64`) and `build-control-panel` (`win-x64`, `win-arm64`) in parallel on `windows-2022` with `fail-fast: false` on every trigger, compiling all four targets on PRs as well as `master`/manual builds. Caches native NuGet packages (`packages/`) keyed on `**/packages.config` and `.NET` NuGet packages (`~/.nuget/packages`) keyed per publish profile on `**/*.csproj`, with all GitHub Actions pinned to full 40-character commit SHAs.
- **Packaging, Aggregation & Artifact Uploads**: Source tarball creation/upload (`source-tarball` -> `source-code-<sha>`), driver CAB packaging and upload (`drivers-x64`, `drivers-arm64`), Control Panel staging and upload (`control-panel-amd64`, `control-panel-arm64`), and the `ubuntu-latest` `package-result` aggregation job (`result` containing `drivers_x64.cab`, `drivers_arm64.cab`, `AmtPtpControlPanel.WinUI3-amd64.exe`, `AmtPtpControlPanel.WinUI3-arm64.exe`) run only on `push` to `master` and `workflow_dispatch` — PR builds compile all four targets without publishing artifacts.

`.github/workflows/lint.yml` (`Lint`):

- **Triggers**: `pull_request` and `push` to `master`.
- **Runner & Checks**: Runs on `ubuntu-latest` with `pre-commit run --all-files` and `dotnet format whitespace --folder AmtPtpControlPanel.WinUI3 --verify-no-changes`.
