#!/usr/bin/env python3
"""Unit tests for tools/check_driver_vcxproj_parity.py."""

from __future__ import annotations

import tempfile
import unittest
from pathlib import Path

import check_driver_vcxproj_parity as parity

MSBUILD_NS = parity.MSBUILD_NS


def _make_vcxproj(
    driver_sign_by_key: dict[tuple[str, str], str] | None = None,
    extra_property_group: str = "",
) -> str:
    """Build a minimal MSBuild .vcxproj XML string for testing."""
    default_block = "    <DriverSign>\n      <FileDigestAlgorithm>sha256</FileDigestAlgorithm>\n    </DriverSign>"
    blocks = []
    for config in ("Debug", "Release", "ReleaseSigned"):
        for platform in ("x64", "ARM64"):
            key = (config, platform)
            if driver_sign_by_key is not None and key in driver_sign_by_key:
                ds_xml = driver_sign_by_key[key]
            else:
                ds_xml = default_block
            blocks.append(
                f"  <ItemDefinitionGroup Condition=\"'$(Configuration)|$(Platform)'=='{config}|{platform}'\">\n"
                f"    <ClCompile />\n"
                f"{ds_xml}\n"
                f"  </ItemDefinitionGroup>"
            )

    body = "\n".join(blocks)
    return (
        '<?xml version="1.0" encoding="utf-8"?>\n'
        f'<Project DefaultTargets="Build" ToolsVersion="12.0" xmlns="{MSBUILD_NS}">\n'
        f"{extra_property_group}\n"
        f"{body}\n"
        "</Project>\n"
    )


class DriverVcxprojParityTests(unittest.TestCase):
    def _write_temp_vcxproj(self, xml_content: str) -> Path:
        tmp = tempfile.NamedTemporaryFile("w", suffix=".vcxproj", encoding="utf-8", delete=False)
        try:
            tmp.write(xml_content)
        finally:
            tmp.close()
        path = Path(tmp.name)
        self.addCleanup(path.unlink, missing_ok=True)
        return path

    def test_valid_parity_passes(self) -> None:
        path = self._write_temp_vcxproj(_make_vcxproj())
        self.assertEqual(parity.check_vcxproj(path), [])
        self.assertEqual(parity.main([str(path)]), 0)

    def test_missing_driver_sign_fails(self) -> None:
        path = self._write_temp_vcxproj(
            _make_vcxproj(driver_sign_by_key={("Debug", "ARM64"): ""})
        )
        errors = parity.check_vcxproj(path)
        self.assertTrue(
            any("Debug|ARM64" in err and "missing <DriverSign>" in err for err in errors),
            f"Expected missing <DriverSign> error, got: {errors}",
        )
        self.assertTrue(
            any("[Debug]: x64/ARM64" in err and "mismatch" in err for err in errors),
            f"Expected x64/ARM64 mismatch error, got: {errors}",
        )
        self.assertEqual(parity.main([str(path)]), 1)

    def test_duplicate_empty_driver_sign_fails(self) -> None:
        path = self._write_temp_vcxproj(
            _make_vcxproj(
                driver_sign_by_key={
                    ("ReleaseSigned", "ARM64"): "    <DriverSign />\n    <DriverSign />"
                }
            )
        )
        errors = parity.check_vcxproj(path)
        self.assertTrue(
            any("ReleaseSigned|ARM64" in err and "found 2" in err for err in errors),
            f"Expected duplicate <DriverSign> error, got: {errors}",
        )
        self.assertTrue(
            any("ReleaseSigned|ARM64" in err and "empty or missing <FileDigestAlgorithm>" in err for err in errors),
            f"Expected empty <DriverSign> error, got: {errors}",
        )

    def test_non_sha256_digest_fails(self) -> None:
        sha1_block = "    <DriverSign>\n      <FileDigestAlgorithm>sha1</FileDigestAlgorithm>\n    </DriverSign>"
        path = self._write_temp_vcxproj(
            _make_vcxproj(driver_sign_by_key={("Release", "ARM64"): sha1_block})
        )
        errors = parity.check_vcxproj(path)
        self.assertTrue(
            any("Release|ARM64" in err and "'sha1'" in err and "expected 'sha256'" in err for err in errors),
            f"Expected non-sha256 error, got: {errors}",
        )
        self.assertTrue(
            any("[Release]: x64/ARM64" in err and "mismatch" in err for err in errors),
            f"Expected x64/ARM64 mismatch error, got: {errors}",
        )

    def test_disabled_api_validator_fails(self) -> None:
        prop_group = (
            "  <PropertyGroup>\n"
            "    <ApiValidator_Enable>False</ApiValidator_Enable>\n"
            "  </PropertyGroup>"
        )
        path = self._write_temp_vcxproj(_make_vcxproj(extra_property_group=prop_group))
        errors = parity.check_vcxproj(path)
        self.assertTrue(
            any("ApiValidator_Enable" in err and "false" in err for err in errors),
            f"Expected ApiValidator_Enable error, got: {errors}",
        )

    def test_repo_driver_projects_pass(self) -> None:
        self.assertEqual(parity.main([]), 0)


if __name__ == "__main__":
    unittest.main()
