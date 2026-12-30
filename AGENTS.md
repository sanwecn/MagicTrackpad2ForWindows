# Agent & Contributor Guidelines

This repository enforces lightweight formatting and lint checks locally via `pre-commit` and in CI via `.github/workflows/lint.yml`.

## Local Setup

Install `pre-commit` and enable the git hooks once per clone:

```bash
python -m pip install --upgrade pre-commit
pre-commit install
```

## Lint and Formatting Checks

Run the exact checks enforced by `.github/workflows/lint.yml` before committing or opening a pull request:

```bash
pre-commit run --all-files
dotnet format whitespace --folder AmtPtpControlPanel.WinUI3 --verify-no-changes
```

### Notes

- **Python (`tools/*.py`)**: Validated and format-checked by Ruff using `ruff.toml`. To auto-fix or format locally, run `ruff check --fix tools` and `ruff format tools`.
- **WinUI 3 C# (`AmtPtpControlPanel.WinUI3`)**: Use `dotnet format whitespace --folder` on Linux rather than a full MSBuild-backed `dotnet format`, because the project targets `net8.0-windows10.0.19041.0` with WinUI 3 build tools that require Windows.
- **Legacy C driver and WinForms files**: `trailing-whitespace` and `end-of-file-fixer` exclude `AmtPtpDeviceUsbUm/`, `AmtPtpHidFilter/`, and `AmtPtpControlPanel/` to avoid bulk reformatting that would obscure `git blame` on upstream C code and designer-generated files. XML syntax validation (`check-xml`) still applies to all XML/project files across the repository.
