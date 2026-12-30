"""Automated verification tests for the unified Windows installer, conflict scanner,
and build pipeline configuration."""

from pathlib import Path
import re
import unittest

try:
    import yaml  # type: ignore
except ImportError:
    yaml = None

REPO_ROOT = Path(__file__).resolve().parents[2]
MAIN_ISS = REPO_ROOT / "installer" / "MagicTrackpad2ForWindows.iss"
SCANNER_ISS = REPO_ROOT / "installer" / "ConflictScanner.iss"
BUILD_INSTALLER_BAT = REPO_ROOT / "installer" / "build_installer.bat"
BUILD_YML = REPO_ROOT / ".github" / "workflows" / "build.yml"
MAKE_BAT = REPO_ROOT / "build" / "make.bat"
MAKE_WIN10_BAT = REPO_ROOT / "build" / "make_win10.bat"
AMD64_INF = REPO_ROOT / "build" / "AmtPtpDevice_AMD64.inf"
ARM64_INF = REPO_ROOT / "build" / "AmtPtpDevice_ARM64.inf"


def is_oem_inf_name(value: str) -> bool:
    v = value.strip().lower()
    return len(v) > 7 and v.startswith("oem") and v.endswith(".inf") and v[3:-4].isdigit()


def is_guid_like(value: str) -> bool:
    v = value.strip()
    return (
        len(v) == 38
        and v[0] == "{"
        and v[37] == "}"
        and v[9] == "-"
        and v[14] == "-"
        and v[19] == "-"
        and v[24] == "-"
    )


def parse_pnputil_and_classify(pnputil_output: str) -> list[dict]:
    """Reference implementation mirroring ConflictScanner.iss ScanDriverStore + ClassifyAndRecordDriver."""
    results = []

    def classify(drv: dict):
        if not drv["published"]:
            return
        orig = drv["original"].strip().lower()
        prov = drv["provider"].strip().lower()
        guid = drv["guid"].strip().lower()

        if (
            "magic utilities" in prov
            or "magicutilities" in prov
            or "magicutilities" in orig
            or "magic_utilities" in orig
        ):
            results.append({**drv, "reason": "Magic Utilities", "blocking": True})
            return

        if (
            "trackpad++" in prov
            or "trackpadplusplus" in prov
            or "trackpad++" in orig
            or "trackpadplusplus" in orig
        ):
            results.append({**drv, "reason": "Trackpad++", "blocking": True})
            return

        if (
            orig
            in {
                "amtptpdevice.inf",
                "amtptpdevicekm.inf",
                "amtptpdeviceusbkm.inf",
                "amtptpdevicespi.inf",
                "amtptpdevicespikm.inf",
                "amtptphidfilter.inf",
            }
            or "bingxing wang" in prov
            or "imbushuo" in prov
            or "vito plantamura" in prov
        ):
            reason = "Previous MagicTrackpad2ForWindows" if "vito plantamura" in prov else "imbushuo"
            results.append({**drv, "reason": reason, "blocking": False})
            return

        if (
            orig.startswith("appleprecisiontrackpad")
            or orig.startswith("applemtp")
            or orig.startswith("appletrackpad")
            or orig.startswith("keymagictrackpad")
            or orig.startswith("applebttrackpad")
            or (
                "apple" in prov
                and guid
                in {
                    "{745a17a0-74d3-11d0-b6fe-00a0c90f57da}",
                    "{4d36e96f-e325-11ce-bfc1-08002be10318}",
                }
                and ("trackpad" in orig or "mtp" in orig or "ptp" in orig)
            )
        ):
            results.append({**drv, "reason": "2021 Apple driver", "blocking": False})

    def empty():
        return {"published": "", "original": "", "provider": "", "class": "", "guid": "", "version": ""}

    current = empty()
    field_idx = 0

    for raw_line in pnputil_output.splitlines():
        line = raw_line.strip()
        if not line:
            if current["published"]:
                classify(current)
                current = empty()
            field_idx = 0
            continue
        if ":" not in line:
            continue
        key, val = [part.strip() for part in line.split(":", 1)]
        if is_oem_inf_name(val):
            if current["published"]:
                classify(current)
                current = empty()
            current["published"] = val
            field_idx = 1
        elif current["published"]:
            field_idx += 1
            if val.lower().endswith(".inf") and not current["original"]:
                current["original"] = val
            elif is_guid_like(val):
                current["guid"] = val
            elif "provider name" in key.lower():
                current["provider"] = val
            elif "class name" in key.lower():
                current["class"] = val
            elif "driver version" in key.lower():
                current["version"] = val
            elif field_idx == 2 and not current["original"]:
                current["original"] = val
            elif field_idx == 3 and not current["provider"]:
                current["provider"] = val
            elif field_idx == 4 and not current["class"]:
                current["class"] = val
            elif field_idx == 6 and not current["version"]:
                current["version"] = val

    if current["published"]:
        classify(current)
    return results


class TestInstallerScripts(unittest.TestCase):
    def setUp(self):
        self.main_iss = MAIN_ISS.read_text(encoding="utf-8")
        self.scanner_iss = SCANNER_ISS.read_text(encoding="utf-8")

    def test_required_files_exist(self):
        for path in [MAIN_ISS, SCANNER_ISS, BUILD_INSTALLER_BAT, BUILD_YML, MAKE_BAT, MAKE_WIN10_BAT]:
            self.assertTrue(path.exists(), f"Missing required file: {path}")

    def test_inno_setup_core_directives(self):
        self.assertIn("PrivilegesRequired=admin", self.main_iss)
        self.assertIn(r"DefaultDirName={autopf}\MagicTrackpad2ForWindows", self.main_iss)
        self.assertIn("UninstallDisplayName=Magic Trackpad 2 for Windows", self.main_iss)
        self.assertIn("ArchitecturesAllowed=x64compatible", self.main_iss)
        self.assertIn("ArchitecturesAllowed=x64 arm64", self.main_iss)
        self.assertIn("SignTool=signtool", self.main_iss)
        self.assertIn("SignedUninstaller=yes", self.main_iss)
        self.assertIn('#include "ConflictScanner.iss"', self.main_iss)

    def test_driver_binaries_not_modified_or_resigned(self):
        files_section = self.main_iss.split("[Files]")[1].split("[Icons]")[0]
        for binary in ["AmtPtpDeviceUsbUm.dll", "AmtPtpHidFilter.sys", "AmtPtpDevice.cat", "AmtPtpDevice.inf"]:
            self.assertIn(binary, files_section)
            for line in files_section.splitlines():
                if binary in line:
                    self.assertNotIn("sign", line.lower(), f"Driver binary must not be signed by Inno Setup: {line}")

    def test_start_menu_and_finish_launch_configured(self):
        self.assertIn(r'Name: "{group}\Magic Trackpad 2 Control Panel"', self.main_iss)
        self.assertIn('Description: "Launch Magic Trackpad 2 Control Panel"', self.main_iss)
        self.assertIn("postinstall skipifsilent", self.main_iss)

    def test_os_and_architecture_guards_present(self):
        self.assertIn("IsWin10Arm64()", self.main_iss)
        self.assertIn("Windows 10 ARM64 is not supported", self.main_iss)
        self.assertIn("IsWin10Amd64()", self.main_iss)
        self.assertIn("MagicTrackpad2ForWindows.cer", self.main_iss)
        self.assertIn("Win10CertConsentCheckBox", self.main_iss)
        self.assertIn("-addstore -f Root", self.main_iss)
        self.assertIn("-addstore -f TrustedPublisher", self.main_iss)

    def test_silent_mode_aborts_on_blocking_conflicts_and_win10_cert(self):
        init_setup = self.main_iss.split("function InitializeSetup(): Boolean;")[1].split("procedure RefreshConflictPageUI();")[0]
        self.assertIn("if SilentMode then", init_setup)
        self.assertIn("RunFullConflictScan();", init_setup)
        self.assertIn("if HasBlockingConflicts() then", init_setup)
        self.assertIn("if IsWin10Amd64() and HasBundledWin10Cert() then", init_setup)

    def test_fs_redirection_disabled_for_64bit_pnputil_and_certutil(self):
        self.assertIn("EnableFsRedirection(False)", self.scanner_iss)
        self.assertIn("EnableFsRedirection(OldRedir)", self.scanner_iss)
        self.assertIn("/add-driver", self.main_iss)
        self.assertIn("/delete-driver", self.scanner_iss)
        self.assertIn("/uninstall /force", self.scanner_iss)

    def test_preprocessor_directives_balanced(self):
        for path, text in [(MAIN_ISS, self.main_iss), (SCANNER_ISS, self.scanner_iss)]:
            depth = 0
            for lineno, line in enumerate(text.splitlines(), 1):
                stripped = line.strip()
                if stripped.startswith(("#if ", "#ifdef ", "#ifndef ")):
                    depth += 1
                elif stripped.startswith("#endif"):
                    depth -= 1
                    self.assertGreaterEqual(depth, 0, f"Unmatched #endif at {path.name}:{lineno}")
            self.assertEqual(depth, 0, f"Unclosed #if/#ifdef/#ifndef in {path.name}")

    def test_pascal_begin_end_balanced(self):
        for path, text in [(MAIN_ISS, self.main_iss), (SCANNER_ISS, self.scanner_iss)]:
            code = text.split("[Code]", 1)[1] if "[Code]" in text else text
            # Strip comments and string literals
            cleaned_lines = []
            for line in code.splitlines():
                if line.strip().startswith("#"):
                    continue
                line = re.sub(r"//.*$", "", line)
                line = re.sub(r"'([^']|'')*'", "''", line)
                cleaned_lines.append(line)
            cleaned = "\n".join(cleaned_lines)
            openers = len(re.findall(r"\b(begin|try|record)\b", cleaned, flags=re.IGNORECASE))
            closers = len(re.findall(r"\bend\b", cleaned, flags=re.IGNORECASE))
            self.assertEqual(
                openers,
                closers,
                f"Unbalanced begin/try/record ({openers}) vs end ({closers}) in {path.name}",
            )

    def test_default_version_matches_inf(self):
        inf_text = AMD64_INF.read_text(encoding="utf-8")
        m_inf = re.search(r"DriverVer\s*=\s*[^,]+,\s*([0-9.]+)", inf_text)
        self.assertIsNotNone(m_inf)
        m_iss = re.search(r'#define\s+AppVersion\s+"([0-9.]+)"', self.main_iss)
        self.assertIsNotNone(m_iss)
        self.assertEqual(m_inf.group(1), m_iss.group(1))


class TestConflictScannerLogic(unittest.TestCase):
    def test_english_pnputil_output_detects_all_conflicts_and_ignores_benign(self):
        sample = """
Microsoft PnP Utility

Published Name:     oem12.inf
Original Name:      magicutilities_mt2.inf
Provider Name:      Magic Utilities
Class Name:         HIDClass
Class GUID:         {745a17a0-74d3-11d0-b6fe-00a0c90f57da}
Driver Version:     05/12/2025 3.1.6.4
Signer Name:        Magic Utilities Pty Ltd

Published Name:     oem15.inf
Original Name:      tpp_driver.inf
Provider Name:      Trackpad++
Class Name:         HIDClass
Class GUID:         {745a17a0-74d3-11d0-b6fe-00a0c90f57da}
Driver Version:     01/02/2024 3.2.0.0

Published Name:     oem21.inf
Original Name:      amtptpdevice.inf
Provider Name:      Bingxing Wang
Class Name:         HIDClass
Class GUID:         {745a17a0-74d3-11d0-b6fe-00a0c90f57da}
Driver Version:     08/10/2021 3885.3983.0.0

Published Name:     oem24.inf
Original Name:      AmtPtpDevice.inf
Provider Name:      Bingxing Wang, Vito Plantamura
Class Name:         HIDClass
Class GUID:         {745a17a0-74d3-11d0-b6fe-00a0c90f57da}
Driver Version:     09/30/2026 2026.3983.1.0

Published Name:     oem30.inf
Original Name:      appleprecisiontrackpad.inf
Provider Name:      Apple Inc.
Class Name:         HIDClass
Class GUID:         {745a17a0-74d3-11d0-b6fe-00a0c90f57da}
Driver Version:     04/20/2021 6.1.8100.0

Published Name:     oem40.inf
Original Name:      usbaapl64.inf
Provider Name:      Apple, Inc.
Class Name:         USBDevice
Class GUID:         {88bae032-5a81-49f0-bc3d-a4ff138216d6}
Driver Version:     06/01/2025 486.0.0.0

Published Name:     oem41.inf
Original Name:      nv_dispi.inf
Provider Name:      NVIDIA
Class Name:         Display
Class GUID:         {4d36e968-e325-11ce-bfc1-08002be10318}
Driver Version:     10/01/2026 32.0.15.6000
"""
        detected = parse_pnputil_and_classify(sample)
        by_oem = {d["published"]: d for d in detected}

        self.assertEqual(set(by_oem.keys()), {"oem12.inf", "oem15.inf", "oem21.inf", "oem24.inf", "oem30.inf"})
        self.assertTrue(by_oem["oem12.inf"]["blocking"])
        self.assertTrue(by_oem["oem15.inf"]["blocking"])
        self.assertFalse(by_oem["oem21.inf"]["blocking"])
        self.assertFalse(by_oem["oem24.inf"]["blocking"])
        self.assertFalse(by_oem["oem30.inf"]["blocking"])
        # Benign Apple iPhone USB driver and NVIDIA display driver must NOT be flagged
        self.assertNotIn("oem40.inf", by_oem)
        self.assertNotIn("oem41.inf", by_oem)

    def test_localized_german_pnputil_output_parsed_correctly(self):
        sample = """
Microsoft-PnP-Hilfsprogramm

Veröffentlichter Name:  oem7.inf
Originalname:           amtptpdevice.inf
Anbietername:           Bingxing Wang, Vito Plantamura
Klassenname:            HIDClass
Klassen-GUID:           {745a17a0-74d3-11d0-b6fe-00a0c90f57da}
Treiberversion:         11/09/2026 2026.3983.1.1000
Signaturgebername:      Microsoft Windows Hardware Compatibility Publisher

Veröffentlichter Name:  oem8.inf
Originalname:           applemtp64.inf
Anbietername:           Apple Inc.
Klassenname:            HIDClass
Klassen-GUID:           {745a17a0-74d3-11d0-b6fe-00a0c90f57da}
Treiberversion:         04/20/2021 6.1.8100.0
"""
        detected = parse_pnputil_and_classify(sample)
        by_oem = {d["published"]: d for d in detected}
        self.assertEqual(set(by_oem.keys()), {"oem7.inf", "oem8.inf"})
        self.assertEqual(by_oem["oem7.inf"]["reason"], "Previous MagicTrackpad2ForWindows")
        self.assertEqual(by_oem["oem8.inf"]["reason"], "2021 Apple driver")


class TestBuildPipelineIntegration(unittest.TestCase):
    def test_github_workflow_valid_yaml_and_preserves_cabs(self):
        workflow_text = BUILD_YML.read_text(encoding="utf-8")
        if yaml is not None:
            data = yaml.safe_load(workflow_text)
            self.assertIn("jobs", data)
            steps = data["jobs"]["build"]["steps"]
            step_names = [s.get("name") for s in steps]
            self.assertIn("Build", step_names)
            self.assertIn("Build Unified Windows Installer", step_names)
            self.assertIn("Upload Build Artifacts", step_names)

            build_step = next(s for s in steps if s.get("name") == "Build")
            self.assertIn("drivers_x64.cab", build_step["run"])
            self.assertIn("drivers_arm64.cab", build_step["run"])

            installer_step = next(s for s in steps if s.get("name") == "Build Unified Windows Installer")
            self.assertIn(r"installer\build_installer.bat", installer_step["run"])
            self.assertIn("MagicTrackpad2ForWindows-Setup", installer_step["run"])
        else:
            # Verify no tabs and required workflow sections/steps are intact
            self.assertNotIn("\t", workflow_text, "YAML must not contain raw tab characters")
            self.assertIn("name: Build", workflow_text)
            self.assertIn("name: Build Unified Windows Installer", workflow_text)
            self.assertIn("name: Upload Build Artifacts", workflow_text)
            self.assertIn("drivers_x64.cab", workflow_text)
            self.assertIn("drivers_arm64.cab", workflow_text)
            self.assertIn(r"installer\build_installer.bat", workflow_text)
            self.assertIn("MagicTrackpad2ForWindows-Setup", workflow_text)

    def test_make_bat_and_make_win10_bat_build_and_sign_installer(self):
        make_bat = MAKE_BAT.read_text(encoding="utf-8")
        self.assertIn("AmtPtpControlPanel.WinUI3.csproj", make_bat)
        self.assertIn("PublishProfile=win-x64", make_bat)
        self.assertIn("PublishProfile=win-arm64", make_bat)
        self.assertIn(r"call ..\installer\build_installer.bat", make_bat)
        self.assertIn("SIGN_SHA1=%sha1TpCp%", make_bat)

        make_win10_bat = MAKE_WIN10_BAT.read_text(encoding="utf-8")
        self.assertIn("MagicTrackpad2ForWindows.cer", make_win10_bat)
        self.assertIn("INCLUDE_ARM64=0", make_win10_bat)
        self.assertIn("MagicTrackpad2ForWindows-Win10-AMD64-Setup", make_win10_bat)
        self.assertIn(r"call ..\installer\build_installer.bat", make_win10_bat)

        build_installer = BUILD_INSTALLER_BAT.read_text(encoding="utf-8")
        self.assertIn("signtool sign", build_installer)
        self.assertIn("ISCC.exe", build_installer)


if __name__ == "__main__":
    unittest.main()
