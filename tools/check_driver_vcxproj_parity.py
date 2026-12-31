#!/usr/bin/env python3
"""Verify x64/ARM64 DriverSign SHA-256 parity and ApiValidator settings in driver .vcxproj files."""

from __future__ import annotations

import argparse
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

MSBUILD_NS = "http://schemas.microsoft.com/developer/msbuild/2003"
NS_PREFIX = f"{{{MSBUILD_NS}}}"

REQUIRED_CONFIGS = ("Debug", "Release", "ReleaseSigned")
REQUIRED_PLATFORMS = ("x64", "ARM64")
EXPECTED_DIGEST = "sha256"

CONDITION_RE = re.compile(
    r"^\s*'\$\(Configuration\)\|\$\(Platform\)'\s*==\s*'([^'|]+)\|([^'|]+)'\s*$"
)

REPO_ROOT = Path(__file__).resolve().parent.parent
DEFAULT_PROJECTS = (
    REPO_ROOT / "AmtPtpDeviceUsbUm" / "MagicTrackpad2PtpDevice.vcxproj",
    REPO_ROOT / "AmtPtpHidFilter" / "AmtPtpHidFilter.vcxproj",
)


def _tag(name: str) -> str:
    return f"{NS_PREFIX}{name}"


def check_vcxproj(path: Path) -> list[str]:
    """Validate DriverSign SHA-256 parity and ApiValidator_Enable in a single .vcxproj file."""
    errors: list[str] = []

    try:
        tree = ET.parse(path)
    except (OSError, ET.ParseError) as exc:
        return [f"{path}: failed to parse XML: {exc}"]

    root = tree.getroot()
    if root.tag != _tag("Project"):
        errors.append(
            f"{path}: unexpected root element '{root.tag}', expected '{_tag('Project')}'"
        )

    # Ensure WDK ApiValidator_Enable is never explicitly disabled.
    for elem in root.iter(_tag("ApiValidator_Enable")):
        value = (elem.text or "").strip().lower()
        if value == "false":
            errors.append(
                f"{path}: <ApiValidator_Enable> must not be set to false (keep WDK default enabled)"
            )

    groups_by_key: dict[tuple[str, str], list[ET.Element]] = {}
    for group in root.findall(_tag("ItemDefinitionGroup")):
        condition = group.attrib.get("Condition", "")
        match = CONDITION_RE.match(condition)
        if not match:
            continue
        key = (match.group(1), match.group(2))
        groups_by_key.setdefault(key, []).append(group)

    digests: dict[tuple[str, str], str | None] = {}

    for config in REQUIRED_CONFIGS:
        for platform in REQUIRED_PLATFORMS:
            key = (config, platform)
            label = f"{config}|{platform}"
            groups = groups_by_key.get(key, [])
            if not groups:
                errors.append(
                    f"{path} [{label}]: missing <ItemDefinitionGroup> block"
                )
                digests[key] = None
                continue

            driver_signs: list[ET.Element] = []
            for group in groups:
                driver_signs.extend(group.findall(_tag("DriverSign")))

            if len(driver_signs) == 0:
                errors.append(f"{path} [{label}]: missing <DriverSign> block")
                digests[key] = None
                continue

            if len(driver_signs) > 1:
                errors.append(
                    f"{path} [{label}]: expected exactly 1 <DriverSign> block, found {len(driver_signs)}"
                )

            recorded_digest: str | None = None
            for idx, ds in enumerate(driver_signs):
                algos = ds.findall(_tag("FileDigestAlgorithm"))
                if len(algos) == 0:
                    errors.append(
                        f"{path} [{label}]: <DriverSign> block #{idx + 1} is empty or missing <FileDigestAlgorithm>"
                    )
                    continue
                if len(algos) > 1:
                    errors.append(
                        f"{path} [{label}]: <DriverSign> block #{idx + 1} has duplicate "
                        f"<FileDigestAlgorithm> elements ({len(algos)})"
                    )
                    continue

                digest_val = (algos[0].text or "").strip()
                if not digest_val:
                    errors.append(
                        f"{path} [{label}]: <FileDigestAlgorithm> is empty (expected '{EXPECTED_DIGEST}')"
                    )
                    continue

                if recorded_digest is None:
                    recorded_digest = digest_val
                if digest_val != EXPECTED_DIGEST:
                    errors.append(
                        f"{path} [{label}]: <FileDigestAlgorithm> is '{digest_val}', "
                        f"expected '{EXPECTED_DIGEST}'"
                    )

            digests[key] = recorded_digest

    # Explicit x64 vs ARM64 parity check per configuration.
    for config in REQUIRED_CONFIGS:
        x64_digest = digests.get((config, "x64"))
        arm64_digest = digests.get((config, "ARM64"))
        if x64_digest != arm64_digest:
            errors.append(
                f"{path} [{config}]: x64/ARM64 DriverSign FileDigestAlgorithm mismatch "
                f"(x64={x64_digest!r}, ARM64={arm64_digest!r})"
            )

    return errors


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description=(
            "Check that driver .vcxproj files define matching SHA-256 <DriverSign> "
            "settings across x64 and ARM64 configurations and do not disable ApiValidator."
        )
    )
    parser.add_argument(
        "projects",
        nargs="*",
        type=Path,
        default=list(DEFAULT_PROJECTS),
        help="Paths to .vcxproj files to validate (defaults to both driver projects).",
    )
    args = parser.parse_args(argv)

    all_errors: list[str] = []
    for project in args.projects:
        all_errors.extend(check_vcxproj(project))

    if all_errors:
        for err in all_errors:
            print(f"ERROR: {err}", file=sys.stderr)
        return 1

    checked = ", ".join(str(p) for p in args.projects)
    print(f"OK: DriverSign SHA-256 parity and ApiValidator checks passed for: {checked}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
