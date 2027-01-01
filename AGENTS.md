# AGENTS.md

Guidance for contributors and coding agents building, linting, and verifying `MagicTrackpad2ForWindows`.

## Repository Components

- `AmtPtpDeviceUsbUm/MagicTrackpad2PtpDevice.vcxproj` — User-Mode Driver Framework (UMDF 2) USB driver (`AmtPtpDeviceUsbUm.dll`) for x64 and ARM64.
- `AmtPtpHidFilter/AmtPtpHidFilter.vcxproj` — Kernel-Mode Driver Framework (KMDF) HID filter driver (`AmtPtpHidFilter.sys`) for x64 and ARM64.
- `AmtPtpControlPanel.WinUI3/AmtPtpControlPanel.WinUI3.csproj` — WinUI 3 Control Panel application (`net8.0-windows10.0.19041.0`) published via `win-x64` and `win-arm64` profiles.
- `build/build.ps1` — Shared PowerShell build, packaging, and signing entrypoint used by both local maintainer workflows and `.github/workflows/build.yml`.
- `build/make.bat` and `build/make_win10.bat` — Thin compatibility wrappers delegating to `build/build.ps1`.
- `build/` INF tooling — Single-source INF template (`AmtPtpDevice.inf.in`), standalone generator/validator (`generate_inf.ps1`), test script (`test_generate_inf.ps1`), and synced pre-build flat manifests (`AmtPtpDevice_AMD64.inf`, `AmtPtpDevice_ARM64.inf`) validated and used by `build/build.ps1`, CI, and pre-build `DriverVer`/hardware-ID consumers.

## Local Windows Build Prerequisites

CI builds run on `windows-2022` (`.github/workflows/build.yml`). To build locally on Windows, install:

1. **Windows 10 / 11** (or Windows Server 2022).
2. **Visual Studio 2022** with:
   - *Desktop development with C++* workload (including MSVC x64 and ARM64 build tools and Spectre-mitigated libraries).
   - *.NET desktop development* workload and the *Windows Driver Kit* individual component (for local signing/catalog tooling such as `inf2cat.exe` and `signtool.exe`).
   - **64-bit MSBuild** (`msbuild.exe` from `MSBuild\Current\Bin\amd64`, e.g. via *x64 Native Tools Command Prompt for VS 2022*) available on `PATH`. Running 32-bit MSBuild under WOW64 sets `PROCESSOR_ARCHITECTURE=x86`, causing WDK `10.0.26100.6584` `ApiValidator` to look for a non-existent `bin\10.0.26100.0\x86\ApiValidator.exe`.
   - Windows Driver Kit (WDK) / Windows SDK C++ NuGet packages (`10.0.26100.6584`) are restored into `.\packages` by `nuget restore`.
3. **NuGet CLI** (`nuget`) available on `PATH`.
4. **.NET 8 SDK** (`dotnet`) with Windows App SDK / WinUI 3 support targeting `net8.0-windows10.0.19041.0`.
5. **`makecab`** (built into Windows) for CAB packaging (`-CreateCabs`).

## Build, Signing, and Packaging Commands

All commands below are run from the repository root and stage artifacts into `result/` by default (override with `-OutputDir <path>`).

### 1. Local Unsigned Build

Restores NuGet packages (pinned in `AmtPtpDeviceUsbUm/packages.config` and `AmtPtpHidFilter/packages.config` into `packages/`), validates the checked-in flat INF files (`build/generate_inf.ps1 -Flat -ValidateOnly`), generates per-architecture `AmtPtpDevice.inf` files from `build/AmtPtpDevice.inf.in`, builds `Release` drivers for `x64` and `ARM64`, publishes `AmtPtpControlPanel.WinUI3` for `win-x64` and `win-arm64`, and stages binaries, generated INFs, and PDBs in `result/`:

```powershell
.\build\build.ps1
```

Pass `-SkipRestore` if NuGet packages are already restored in `packages\`. Pass `-Version <semver>` (defaults to exact git tag or `0.0.0-dev`) and `-UpdateChannelRepository <owner/repo>` (defaults to `sanwecn/MagicTrackpad2ForWindows`) to stamp Control Panel version and GitHub Releases update-channel metadata.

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

### 3. CI-Parity Build (Unsigned + CAB Archives)

Matches `.github/workflows/build.yml`: builds all four driver targets (`AmtPtpDeviceUsbUm` and `AmtPtpHidFilter` for `x64` and `ARM64`) with WDK `ApiValidator` enabled, publishes both WinUI 3 executables, and creates `result/drivers_x64.cab` and `result/drivers_arm64.cab`:

```powershell
.\build\build.ps1 -CreateCabs
```

To build a single component or architecture (as used by the parallel CI matrix jobs), pass `-Component <All|Drivers|ControlPanel>` and `-Platform <All|x64|ARM64>`:

```powershell
.\build\build.ps1 -Component Drivers -Platform x64 -CreateCabs
.\build\build.ps1 -Component ControlPanel -Platform ARM64
```

`ApiValidator_Enable` **must remain enabled** (its default state in both `.vcxproj` files) during both local and CI driver builds. Do not disable `ApiValidator_Enable` via MSBuild properties or `.vcxproj` edits; if ApiValidator reports a Universal DDI violation, replace the non-Universal API call or library dependency with a Universal-compliant equivalent so local and CI builds remain consistent.

### 4. Local Signed Windows 11 Release

Builds all binaries (generating and validating per-architecture `AmtPtpDevice.inf` files from `build/AmtPtpDevice.inf.in`), signs `result/AmtPtpControlPanel.WinUI3-amd64.exe` and `result/AmtPtpControlPanel.WinUI3-arm64.exe` using SHA-256 digests and RFC 3161 SHA-256 timestamps (`/tr http://timestamp.digicert.com /td sha256`), signs all four driver binaries, generates AMD64 and ARM64 `.cat` files via `inf2cat.exe`, and signs both catalogs:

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

### 5. Windows 10 AMD64 Repackaging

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
python tools/check_driver_vcxproj_parity.py
python tools/check_protocol_contracts.py
python -m unittest discover -s tools -p "test_*.py" -v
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
- **Parallel Compilation, Tests & Caching**: Runs `build-drivers` (`x64`, `ARM64` via `.\build\build.ps1 -Component Drivers -Platform <platform>` with 64-bit MSBuild `msbuild-architecture: x64`, WDK `ApiValidator` enabled, and generated INF inputs from `build/generate_inf.ps1`) and `build-control-panel` (`win-x64`, `win-arm64` via `.\build\build.ps1 -Component ControlPanel -Platform <platform>`) in parallel on `windows-2022` with `fail-fast: false`, alongside all four automated test jobs on every trigger:
  - `test-host-c-driver` (`ubuntu-latest`): runs `make -C tests CC=gcc test` and `make -C tests CC=gcc test-asan`.
  - `test-windows-pipe` (`windows-2022`): builds and runs the native pipe server DLL and `tests/windows_pipe_test/WindowsPipeContractTests.csproj`.
  - `test-shared-ipc` (`windows-2022`): runs `AmtPtpControlPanel.Shared.Tests/AmtPtpControlPanel.Shared.Tests.csproj` for both `Modern` (`-p:TestTarget=Modern`) and `Legacy` (`-p:TestTarget=Legacy`) targets.
  - `test-winui3-unit` (`ubuntu-latest`): runs `dotnet test AmtPtpControlPanel.WinUI3.Tests/AmtPtpControlPanel.WinUI3.Tests.csproj -c Release`.
  Caches native NuGet packages (`packages/`, passing `-SkipRestore` on cache hit) keyed on `**/packages.config` and `.NET` NuGet packages (`~/.nuget/packages`) keyed per publish profile on `**/*.csproj`, with all GitHub Actions pinned to full 40-character commit SHAs.
- **Packaging, Checksums, Provenance & Artifact Uploads**: Source tarball creation and upload from the visible `source-artifact/` directory with `.sha256` checksum and `if-no-files-found: error` (`source-tarball` -> `source-code-<sha>`), driver CAB packaging (`-CreateCabs` using generated `AmtPtpDevice.inf`) and upload (`drivers-x64`, `drivers-arm64`), Control Panel upload (`control-panel-amd64`, `control-panel-arm64`), the `ubuntu-latest` `package-result` aggregation job (`result` containing `drivers_x64.cab`, `drivers_arm64.cab`, `AmtPtpControlPanel.WinUI3-amd64.exe`, `AmtPtpControlPanel.WinUI3-arm64.exe`, and `SHA256SUMS.txt`), and the least-privilege `release` job (checksum verification and `actions/attest-build-provenance` on trusted `master`/`v*`/`release/*` refs) run only on `push` to `master` and `workflow_dispatch` — PR builds compile all four targets and run INF validation and all four test jobs without publishing artifacts.

`.github/workflows/lint.yml` (`Lint`):

- **Triggers**: `pull_request` and `push` to `master`.
- **Runner & Checks**: Runs on `ubuntu-latest` with `pre-commit run --all-files`, `python tools/check_driver_vcxproj_parity.py`, `python tools/check_protocol_contracts.py`, `python -m unittest discover -s tools -p "test_*.py" -v`, and `dotnet format whitespace --folder AmtPtpControlPanel.WinUI3 --verify-no-changes`.

## Guardrails

- Keep `build/build.ps1` compatible with both Windows PowerShell 5.1 and PowerShell 7+.
- Never hardcode certificate thumbprints, signing secrets, or dated local folder names in scripts.
- Never reference or package the legacy WinForms `AmtPtpControlPanel.exe`; always publish and stage `AmtPtpControlPanel.WinUI3`.
- Keep WDK `ApiValidator` enabled (`ApiValidator_Enable` default) in both local and CI driver builds using 64-bit MSBuild (`MSBuild\Current\Bin\amd64`); do not disable it in CI or modify `.vcxproj` files on disk.
- Never recursively delete `-OutputDir` in `build/build.ps1`; always reject unsafe destinations (filesystem roots, repository root/ancestors, protected repo directories, overlapping inputs) and stage into a fresh owned temporary directory before publishing artifacts.
- Edit driver INF changes only in `build/AmtPtpDevice.inf.in` and keep the checked-in flat manifests (`build/AmtPtpDevice_AMD64.inf`, `build/AmtPtpDevice_ARM64.inf`) synchronized via `build/generate_inf.ps1 -Flat`.
