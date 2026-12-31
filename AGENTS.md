# AGENTS.md

Guidance for contributors and coding agents building, linting, and verifying `MagicTrackpad2ForWindows`.

## Repository Components

- `AmtPtpDeviceUsbUm/MagicTrackpad2PtpDevice.vcxproj` — User-Mode Driver Framework (UMDF 2) USB driver (`AmtPtpDeviceUsbUm.dll`) for x64 and ARM64.
- `AmtPtpHidFilter/AmtPtpHidFilter.vcxproj` — Kernel-Mode Driver Framework (KMDF) HID filter driver (`AmtPtpHidFilter.sys`) for x64 and ARM64.
- `AmtPtpControlPanel.WinUI3/AmtPtpControlPanel.WinUI3.csproj` — WinUI 3 Control Panel application (`net8.0-windows10.0.19041.0`) published for `win-x64` and `win-arm64`.
- `build/` — INF template (`AmtPtpDevice.inf.in`) and standalone generator/validator (`generate_inf.ps1`) used to produce and verify per-architecture `AmtPtpDevice.inf` files (`NTamd64` / `NTARM64`) for CI, local builds (`make.bat`), and pre-build diagnostics.

## Local Windows Build Prerequisites

CI builds run on `windows-2022` (`.github/workflows/build.yml`). To build locally on Windows, install:

1. **Windows 10 / 11** (or Windows Server 2022).
2. **Visual Studio 2022** with:
   - *Desktop development with C++* workload (including MSVC x64 and ARM64 build tools and Spectre-mitigated libraries).
   - **MSBuild** (`msbuild.exe`) available on `PATH` (for example, via *Developer Command Prompt for VS 2022* or *Developer PowerShell for VS 2022*).
   - Windows Driver Kit (WDK) / Windows SDK C++ NuGet packages (`10.0.26100.6584`) are restored into `.\packages` by `nuget restore`.
3. **NuGet CLI** (`nuget`) available on `PATH`.
4. **.NET 8 SDK** (`dotnet`) with Windows App SDK / WinUI 3 support targeting `net8.0-windows10.0.19041.0`.
5. **Git Bash** (optional, if running the exact bash commands from CI) and **`makecab`** (built into Windows) for CAB packaging.

## Local Build Commands (Matching CI)

Run these commands from the repository root.

### 1. Restore NuGet Packages

```powershell
nuget restore ./AmtPtpDeviceUsbUm/MagicTrackpad2PtpDevice.vcxproj -PackagesDirectory .\packages
nuget restore ./AmtPtpHidFilter/AmtPtpHidFilter.vcxproj -PackagesDirectory .\packages
```

### 2. Build Drivers (MSBuild — Release, x64 and ARM64)

In CI, API Validator is disabled before invoking MSBuild. Locally, you can pass `-p:ApiValidator_Enable=false` to avoid modifying `.vcxproj` files, or run the exact MSBuild commands used in `.github/workflows/build.yml`:

```bash
msbuild.exe ./AmtPtpDeviceUsbUm/MagicTrackpad2PtpDevice.vcxproj -p:Configuration=Release -p:Platform=x64
msbuild.exe ./AmtPtpHidFilter/AmtPtpHidFilter.vcxproj -p:Configuration=Release -p:Platform=x64
msbuild.exe ./AmtPtpDeviceUsbUm/MagicTrackpad2PtpDevice.vcxproj -p:Configuration=Release -p:Platform=ARM64
msbuild.exe ./AmtPtpHidFilter/AmtPtpHidFilter.vcxproj -p:Configuration=Release -p:Platform=ARM64
```

*(If WDK API Validator fails on a local machine without full WDK validation tooling, append `-p:ApiValidator_Enable=false` to each `msbuild.exe` command.)*

### 3. Publish WinUI 3 Control Panel (`dotnet publish`)

```bash
dotnet publish ./AmtPtpControlPanel.WinUI3/AmtPtpControlPanel.WinUI3.csproj -c Release -p:PublishProfile=win-x64
dotnet publish ./AmtPtpControlPanel.WinUI3/AmtPtpControlPanel.WinUI3.csproj -c Release -p:PublishProfile=win-arm64
```

### 4. Generate and Validate Driver INF Files (Standalone / Diagnostics)

To generate and validate `build/result/AMD64/AmtPtpDevice.inf` and `build/result/ARM64/AmtPtpDevice.inf` (checking both architecture sections, matching `DriverVer`, and no unexpanded `@...@` tokens) without running MSBuild or signing:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build/generate_inf.ps1
```

Pass `-ValidateOnly` to validate already-generated INF files without rewriting them, or `-OutputDir <path>` to write to a custom directory.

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
- **Compilation**: NuGet restore, x64/ARM64 driver MSBuild builds, and `win-x64`/`win-arm64` WinUI 3 publishes run on every trigger.
- **Packaging & Artifact Uploads**: Source tarball creation/upload (`source-code-<sha>`), driver CAB packaging (`makecab`), and build artifact upload (`result`) run only on `push` to `master` and `workflow_dispatch`.

`.github/workflows/lint.yml` (`Lint`):

- **Triggers**: `pull_request` and `push` to `master`.
- **Runner & Checks**: Runs on `ubuntu-latest` with `pre-commit run --all-files` and `dotnet format whitespace --folder AmtPtpControlPanel.WinUI3 --verify-no-changes`.
