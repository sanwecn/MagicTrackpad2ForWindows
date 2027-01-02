"""Unit tests for tools/check_protocol_contracts.py using mutated temporary fixtures."""

from __future__ import annotations

import io
import shutil
import sys
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path

TOOLS_DIR = Path(__file__).resolve().parent
REPO_ROOT = TOOLS_DIR.parent
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import check_protocol_contracts as verifier  # noqa: E402

CONTRACT_FILES = (
    "AmtPtpHidFilter/include/ControlDevice.h",
    "AmtPtpHidFilter/ControlDevice.c",
    "AmtPtpHidFilter/include/Driver.h",
    "AmtPtpHidFilter/Driver.c",
    "AmtPtpDeviceUsbUm/ControlPanel.c",
    "AmtPtpDeviceUsbUm/Device.c",
    "common/ThreeFingerDrag.h",
    "common/include/BatteryProtocol.h",
    "common/include/MagicTrackpad2Descriptor.h",
    "common/include/PtpProtocol.h",
    "AmtPtpControlPanel.Shared/DeviceIpcClient.cs",
    "AmtPtpControlPanel.WinUI3/SettingsService.cs",
    "AmtPtpControlPanel.WinUI3/TouchpadReader.cs",
)


class ProtocolContractVerifierTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self.fixture_root = Path(self._tmp.name)
        for rel_path in CONTRACT_FILES:
            src = REPO_ROOT / rel_path
            dst = self.fixture_root / rel_path
            dst.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(src, dst)

    def tearDown(self) -> None:
        self._tmp.cleanup()

    def _mutate(self, rel_path: str, old: str, new: str) -> None:
        path = self.fixture_root / rel_path
        content = path.read_text(encoding="utf-8")
        self.assertIn(old, content, f"Expected snippet not found in {rel_path}: {old!r}")
        path.write_text(content.replace(old, new, 1), encoding="utf-8")

    def _run_cli(self) -> tuple[int, str, str]:
        stdout = io.StringIO()
        stderr = io.StringIO()
        with redirect_stdout(stdout), redirect_stderr(stderr):
            exit_code = verifier.main(["--repo-root", str(self.fixture_root)])
        return exit_code, stdout.getvalue(), stderr.getvalue()

    def test_unmodified_fixture_passes_all_four_groups(self) -> None:
        exit_code, stdout, stderr = self._run_cli()
        self.assertEqual(exit_code, 0, f"Unexpected failure:\n{stdout}\n{stderr}")
        self.assertEqual(stderr, "")
        self.assertIn("Bluetooth IPC", stdout)
        self.assertIn("USB Named-Pipe IPC", stdout)
        self.assertIn("Registry Settings", stdout)
        self.assertIn("HID Vendor Usages", stdout)
        self.assertIn("All 4 contract groups passed", stdout)

    def test_detects_bluetooth_ioctl_function_code_mutation(self) -> None:
        self._mutate(
            "AmtPtpHidFilter/include/ControlDevice.h",
            "#define IOCTL_PTPFILTER_ACTUATE          "
            "CTL_CODE(FILE_DEVICE_UNKNOWN, 0x802, METHOD_BUFFERED, FILE_WRITE_ACCESS)",
            "#define IOCTL_PTPFILTER_ACTUATE          "
            "CTL_CODE(FILE_DEVICE_UNKNOWN, 0x8FF, METHOD_BUFFERED, FILE_WRITE_ACCESS)",
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("IOCTL_PTPFILTER_ACTUATE", stderr)
        self.assertIn("0x8FF", stderr)
        self.assertIn("0x802", stderr)

    def test_detects_bluetooth_ioctl_access_flag_mutation(self) -> None:
        self._mutate(
            "AmtPtpHidFilter/include/ControlDevice.h",
            "CTL_CODE(FILE_DEVICE_UNKNOWN, 0x802, METHOD_BUFFERED, FILE_WRITE_ACCESS)",
            "CTL_CODE(FILE_DEVICE_UNKNOWN, 0x802, METHOD_BUFFERED, FILE_ANY_ACCESS)",
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("IOCTL_PTPFILTER_ACTUATE", stderr)
        self.assertIn("FILE_ANY_ACCESS", stderr)

    def test_detects_bluetooth_ioctl_transfer_method_mutation(self) -> None:
        self._mutate(
            "AmtPtpHidFilter/include/ControlDevice.h",
            "CTL_CODE(FILE_DEVICE_UNKNOWN, x, METHOD_BUFFERED, FILE_ANY_ACCESS)",
            "CTL_CODE(FILE_DEVICE_UNKNOWN, x, METHOD_NEITHER, FILE_ANY_ACCESS)",
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("IOCTL_PTPFILTER_RELOAD_SETTINGS", stderr)
        self.assertIn("METHOD_NEITHER", stderr)

    def test_detects_csharp_ctl_code_constant_mutation(self) -> None:
        self._mutate(
            "AmtPtpControlPanel.Shared/DeviceIpcClient.cs",
            "private const uint FILE_WRITE_ACCESS = 0x0002;",
            "private const uint FILE_WRITE_ACCESS = 0x0001;",
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("FILE_WRITE_ACCESS", stderr)

    def test_detects_bluetooth_symlink_mutation(self) -> None:
        self._mutate(
            "AmtPtpHidFilter/ControlDevice.c",
            'L"\\\\DosDevices\\\\AmtPtpHapticDeviceUm"',
            'L"\\\\DosDevices\\\\AmtPtpHapticDeviceRenamed"',
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("hapticDeviceSymLink", stderr)
        self.assertIn("DefaultBluetoothHapticDevicePath", stderr)

    def test_detects_usb_pipe_opcode_mutation(self) -> None:
        self._mutate(
            "AmtPtpDeviceUsbUm/ControlPanel.c",
            "#define CONTROLPANEL_CMD_ACTUATE            0x02",
            "#define CONTROLPANEL_CMD_ACTUATE            0x7F",
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("CONTROLPANEL_CMD_ACTUATE", stderr)
        self.assertIn("0x7F", stderr)
        self.assertIn("0x02", stderr)

    def test_detects_usb_pipe_name_mutation(self) -> None:
        self._mutate(
            "AmtPtpControlPanel.Shared/DeviceIpcClient.cs",
            'public const string DefaultBatteryPipeName = "AmtPtpBatteryUsbUmInterface";',
            'public const string DefaultBatteryPipeName = "AmtPtpBatteryUsbUmV2";',
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("CONTROLPANEL_BATTERY_PIPE_NAME", stderr)
        self.assertIn("DefaultBatteryPipeName", stderr)

    def test_detects_usb_status_byte_mutation(self) -> None:
        self._mutate(
            "AmtPtpDeviceUsbUm/ControlPanel.c",
            "#define CONTROLPANEL_STATUS_FAIL    0xFF",
            "#define CONTROLPANEL_STATUS_FAIL    0xEE",
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("CONTROLPANEL_STATUS_FAIL", stderr)

    def test_detects_battery_charging_state_enum_mutation(self) -> None:
        self._mutate(
            "common/include/BatteryProtocol.h",
            "#define AMT_BATTERY_CHARGING_CHARGING       2",
            "#define AMT_BATTERY_CHARGING_CHARGING       9",
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("AMT_BATTERY_CHARGING_CHARGING", stderr)
        self.assertIn("BatteryChargingState.Charging", stderr)

    def test_detects_battery_protocol_version_mutation(self) -> None:
        self._mutate(
            "common/include/BatteryProtocol.h",
            "#define AMT_BATTERY_PIPE_VERSION_1          1",
            "#define AMT_BATTERY_PIPE_VERSION_1          2",
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("AMT_BATTERY_PIPE_VERSION_1", stderr)
        self.assertIn("BatteryProtocolVersion1", stderr)

    def test_detects_usb_registry_default_mutation(self) -> None:
        self._mutate(
            "AmtPtpDeviceUsbUm/Device.c",
            "#define PTP_DEFAULT_FEEDBACK_CLICK        0x08081EUL",
            "#define PTP_DEFAULT_FEEDBACK_CLICK        0x010101UL",
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("FeedbackClick", stderr)
        self.assertIn("0x00010101", stderr)
        self.assertIn("0x0008081E", stderr)

    def test_detects_bluetooth_header_registry_default_mutation(self) -> None:
        self._mutate(
            "AmtPtpHidFilter/include/Driver.h",
            "#define PTP_DEFAULT_FEEDBACK_RELEASE 0x020218UL",
            "#define PTP_DEFAULT_FEEDBACK_RELEASE 0x030318UL",
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("FeedbackRelease", stderr)

    def test_detects_shared_tfd_delay_default_mutation(self) -> None:
        self._mutate(
            "common/ThreeFingerDrag.h",
            "#define TFD_DEFAULT_RELEASE_DELAY_MS  300U",
            "#define TFD_DEFAULT_RELEASE_DELAY_MS  450U",
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("ThreeFingerDragReleaseDelayMs", stderr)

    def test_detects_csharp_signed_dword_default_mutation(self) -> None:
        self._mutate(
            "AmtPtpControlPanel.WinUI3/SettingsService.cs",
            "public int StopPressure = -1;",
            "public int StopPressure = 0;",
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("StopPressure", stderr)

    def test_detects_registry_value_name_drift(self) -> None:
        self._mutate(
            "AmtPtpControlPanel.WinUI3/SettingsService.cs",
            '"PalmRejection",',
            '"PalmRejectionV2",',
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("Registry value name set mismatch", stderr)

    def test_detects_allow_non_admin_access_default_drift(self) -> None:
        self._mutate(
            "AmtPtpDeviceUsbUm/ControlPanel.c",
            'ReadSettingValue(L"AllowNonAdminAccess", 0)',
            'ReadSettingValue(L"AllowNonAdminAccess", 1)',
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("AllowNonAdminAccess", stderr)

    def test_detects_hid_vendor_usage_mutation(self) -> None:
        self._mutate(
            "common/include/MagicTrackpad2Descriptor.h",
            "USAGE, 0x03, /* TouchMajor (raw ellipse major axis) */",
            "USAGE, 0x09, /* TouchMajor (raw ellipse major axis) */",
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("TouchMajor", stderr)
        self.assertIn("VendorTouchMajor", stderr)
        self.assertIn("0x09", stderr)
        self.assertIn("0x03", stderr)

    def test_detects_hid_vendor_usage_page_mutation(self) -> None:
        self._mutate(
            "common/include/MagicTrackpad2Descriptor.h",
            "USAGE_PAGE_1, 0x00, 0xff,",
            "USAGE_PAGE_1, 0x01, 0xff,",
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("0xFF01", stderr)
        self.assertIn("0xFF00", stderr)

    def test_fails_closed_when_symbol_is_missing(self) -> None:
        self._mutate(
            "AmtPtpHidFilter/include/ControlDevice.h",
            "#define IOCTL_PTPFILTER_ACTUATE          "
            "CTL_CODE(FILE_DEVICE_UNKNOWN, 0x802, METHOD_BUFFERED, FILE_WRITE_ACCESS)",
            "// removed",
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("Missing C macro IOCTL_PTPFILTER_ACTUATE", stderr)

    def test_fails_closed_when_source_file_is_missing(self) -> None:
        (self.fixture_root / "AmtPtpControlPanel.WinUI3/TouchpadReader.cs").unlink()
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("Missing required source file", stderr)

    def test_fails_closed_when_expression_is_unparseable(self) -> None:
        self._mutate(
            "AmtPtpDeviceUsbUm/ControlPanel.c",
            "#define CONTROLPANEL_CMD_ACTUATE            0x02",
            "#define CONTROLPANEL_CMD_ACTUATE            UNDEFINED_OPCODE",
        )
        exit_code, _, stderr = self._run_cli()
        self.assertNotEqual(exit_code, 0)
        self.assertIn("Undefined macro UNDEFINED_OPCODE", stderr)


if __name__ == "__main__":
    unittest.main()
