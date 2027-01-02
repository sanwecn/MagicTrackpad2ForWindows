#!/usr/bin/env python3
"""Verify cross-module protocol contract parity between C drivers and C# Control Panel.

Checks four contract groups using only the Python standard library:
1. Bluetooth IPC: IOCTLs (ControlDevice.h <-> DeviceIpcClient.cs) and device symbolic links
   (ControlDevice.c <-> DeviceIpcClient.cs).
2. USB Named-Pipe IPC: pipe names, command opcodes, and response status bytes
   (ControlPanel.c <-> DeviceIpcClient.cs).
3. Registry Settings: value names and default fallback values across USB driver
   (AmtPtpDeviceUsbUm/Device.c, ControlPanel.c), Bluetooth driver (AmtPtpHidFilter/include/Driver.h,
   Driver.c, ControlDevice.c), shared header (common/ThreeFingerDrag.h), and C# Control Panel
   (AmtPtpControlPanel.WinUI3/SettingsService.cs).
4. HID Vendor Usages: vendor usage page and per-finger vendor usages
   (common/include/MagicTrackpad2Descriptor.h, common/include/PtpProtocol.h <->
   AmtPtpControlPanel.WinUI3/TouchpadReader.cs).

Fails closed (exit code 1) if any expected file, symbol, macro, or constant is missing,
cannot be parsed, or diverges between modules.
"""

from __future__ import annotations

import argparse
import dataclasses
import re
import sys
from pathlib import Path

# Standard Windows CTL_CODE definitions (from wdm.h / winioctl.h).
WIN32_DEVICE_TYPES: dict[str, int] = {
    "FILE_DEVICE_UNKNOWN": 0x00000022,
}

WIN32_METHODS: dict[str, int] = {
    "METHOD_BUFFERED": 0,
    "METHOD_IN_DIRECT": 1,
    "METHOD_OUT_DIRECT": 2,
    "METHOD_NEITHER": 3,
}

WIN32_ACCESS: dict[str, int] = {
    "FILE_ANY_ACCESS": 0,
    "FILE_READ_ACCESS": 0x0001,
    "FILE_WRITE_ACCESS": 0x0002,
}

# Tokenizer that preserves string literals while stripping /* ... */ and // ... comments.
_C_TOKEN_RE = re.compile(
    r"""
    (?P<str>L?"(?:\\.|[^"\\])*")
    | (?P<char>L?'(?:\\.|[^'\\])*')
    | (?P<block>/\*[\s\S]*?\*/)
    | (?P<line>//[^\n]*)
    """,
    re.VERBOSE,
)

_CS_TOKEN_RE = re.compile(
    r"""
    (?P<verbatim>@"(?:""|[^"])*")
    | (?P<str>"(?:\\.|[^"\\])*")
    | (?P<char>'(?:\\.|[^'\\])*')
    | (?P<block>/\*[\s\S]*?\*/)
    | (?P<line>//[^\n]*)
    """,
    re.VERBOSE,
)


class ContractParseError(Exception):
    """Raised when an expected file, symbol, macro, or constant cannot be parsed."""


@dataclasses.dataclass(frozen=True)
class IoctlSpec:
    device_type: str
    function: int
    method: str
    access: str
    code: int

    def format(self) -> str:
        return (
            f"CTL_CODE({self.device_type}, 0x{self.function:X}, "
            f"{self.method}, {self.access}) [0x{self.code:08X}]"
        )


@dataclasses.dataclass
class GroupResult:
    name: str
    checks: int = 0
    errors: list[str] = dataclasses.field(default_factory=list)

    @property
    def ok(self) -> bool:
        return not self.errors


def read_text(repo_root: Path, rel_path: str) -> str:
    path = repo_root / rel_path
    if not path.is_file():
        raise ContractParseError(f"Missing required source file: {rel_path}")
    return path.read_text(encoding="utf-8-sig")


def strip_c_comments(source: str) -> str:
    def _replace(match: re.Match[str]) -> str:
        if match.group("block") is not None:
            return "\n" * match.group("block").count("\n")
        if match.group("line") is not None:
            return ""
        return match.group(0)

    return _C_TOKEN_RE.sub(_replace, source)


def strip_cs_comments(source: str) -> str:
    def _replace(match: re.Match[str]) -> str:
        if match.group("block") is not None:
            return "\n" * match.group("block").count("\n")
        if match.group("line") is not None:
            return ""
        return match.group(0)

    return _CS_TOKEN_RE.sub(_replace, source)


def join_c_line_continuations(source: str) -> str:
    return re.sub(r"\\\r?\n", " ", source)


def unescape_c_string(raw: str) -> str:
    if raw.startswith('L"') and raw.endswith('"'):
        inner = raw[2:-1]
    elif raw.startswith('"') and raw.endswith('"'):
        inner = raw[1:-1]
    else:
        raise ContractParseError(f"Invalid C string literal: {raw!r}")

    out: list[str] = []
    i = 0
    while i < len(inner):
        if inner[i] == "\\" and i + 1 < len(inner):
            nxt = inner[i + 1]
            if nxt in ("\\", '"', "'"):
                out.append(nxt)
            elif nxt == "n":
                out.append("\n")
            elif nxt == "r":
                out.append("\r")
            elif nxt == "t":
                out.append("\t")
            else:
                raise ContractParseError(f"Unsupported escape sequence \\{nxt} in {raw!r}")
            i += 2
        else:
            out.append(inner[i])
            i += 1
    return "".join(out)


def unescape_cs_string(raw: str) -> str:
    if raw.startswith('@"') and raw.endswith('"'):
        return raw[2:-1].replace('""', '"')
    if raw.startswith('"') and raw.endswith('"'):
        return unescape_c_string(raw)
    raise ContractParseError(f"Invalid C# string literal: {raw!r}")


def parse_c_int(expr: str, source_desc: str) -> int:
    cleaned = expr.strip()
    while cleaned.startswith("(") and cleaned.endswith(")"):
        cleaned = cleaned[1:-1].strip()
    match = re.fullmatch(r"([+-]?(?:0[xX][0-9a-fA-F]+|\d+))[uUlL]*", cleaned)
    if not match:
        raise ContractParseError(f"Cannot parse C integer literal {expr!r} in {source_desc}")
    return int(match.group(1), 0)


def parse_cs_int(expr: str, source_desc: str) -> int:
    cleaned = expr.strip()
    while cleaned.startswith("(") and cleaned.endswith(")"):
        cleaned = cleaned[1:-1].strip()
    cleaned = cleaned.replace("_", "")
    match = re.fullmatch(r"([+-]?(?:0[xX][0-9a-fA-F]+|\d+))[uUlL]*", cleaned)
    if not match:
        raise ContractParseError(f"Cannot parse C# integer literal {expr!r} in {source_desc}")
    return int(match.group(1), 0)


def normalize_dword(value: int, source_desc: str) -> int:
    if not (-0x80000000 <= value <= 0xFFFFFFFF):
        raise ContractParseError(f"Value {value} out of 32-bit DWORD range in {source_desc}")
    return value & 0xFFFFFFFF


def compute_ctl_code(device_type: str, function: int, method: str, access: str, source_desc: str) -> IoctlSpec:
    if device_type not in WIN32_DEVICE_TYPES:
        raise ContractParseError(f"Unknown CTL_CODE device type {device_type!r} in {source_desc}")
    if method not in WIN32_METHODS:
        raise ContractParseError(f"Unknown CTL_CODE method {method!r} in {source_desc}")
    if access not in WIN32_ACCESS:
        raise ContractParseError(f"Unknown CTL_CODE access {access!r} in {source_desc}")
    code = (
        (WIN32_DEVICE_TYPES[device_type] << 16)
        | (WIN32_ACCESS[access] << 14)
        | (function << 2)
        | WIN32_METHODS[method]
    )
    return IoctlSpec(device_type=device_type, function=function, method=method, access=access, code=code)


_AMBIGUOUS_DEFINE = object()


def parse_c_defines(source: str, source_desc: str) -> dict[str, str | object]:
    cleaned = join_c_line_continuations(strip_c_comments(source))
    defines: dict[str, str | object] = {}
    for match in re.finditer(r"^\s*#\s*define\s+([A-Za-z_][A-Za-z0-9_]*)\b(?!\()([^\n]*)$", cleaned, re.MULTILINE):
        name = match.group(1)
        value = match.group(2).strip()
        if name in defines and defines[name] != value:
            defines[name] = _AMBIGUOUS_DEFINE
        else:
            defines[name] = value
    return defines


def require_c_define(defines: dict[str, str | object], name: str, source_desc: str) -> str:
    if name not in defines:
        raise ContractParseError(f"Missing C macro {name} in {source_desc}")
    value = defines[name]
    if value is _AMBIGUOUS_DEFINE or not isinstance(value, str):
        raise ContractParseError(f"Conflicting duplicate #define {name} in {source_desc}")
    return value


def resolve_c_int_expr(
    expr: str,
    macros: dict[str, str | object],
    source_desc: str,
    _seen: frozenset[str] = frozenset(),
) -> int:
    token = expr.strip()
    while token.startswith("(") and token.endswith(")"):
        token = token[1:-1].strip()
    if re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", token):
        if token in _seen:
            raise ContractParseError(f"Cyclic macro reference {token} in {source_desc}")
        if token not in macros:
            raise ContractParseError(f"Undefined macro {token} referenced in {source_desc}")
        macro_val = macros[token]
        if macro_val is _AMBIGUOUS_DEFINE or not isinstance(macro_val, str):
            raise ContractParseError(f"Conflicting duplicate #define {token} referenced in {source_desc}")
        return resolve_c_int_expr(macro_val, macros, source_desc, _seen | {token})
    return parse_c_int(token, source_desc)


def parse_cs_string_const(source: str, name: str, source_desc: str) -> str:
    pattern = re.compile(
        rf"\bconst\s+string\s+{re.escape(name)}\s*=\s*(@\"(?:[^\"]|\"\")*\"|\"(?:\\.|[^\"\\])*\")\s*;"
    )
    matches = pattern.findall(source)
    if len(matches) != 1:
        raise ContractParseError(
            f"Expected exactly 1 const string {name} in {source_desc}, found {len(matches)}"
        )
    return unescape_cs_string(matches[0])


def parse_cs_int_const(source: str, cs_type: str, name: str, source_desc: str) -> int:
    pattern = re.compile(rf"\bconst\s+{re.escape(cs_type)}\s+{re.escape(name)}\s*=\s*([^;]+);")
    matches = pattern.findall(source)
    if len(matches) != 1:
        raise ContractParseError(
            f"Expected exactly 1 const {cs_type} {name} in {source_desc}, found {len(matches)}"
        )
    return parse_cs_int(matches[0], f"{source_desc}:{name}")


def parse_cs_enum_values(source: str, enum_name: str, source_desc: str) -> dict[str, int]:
    match = re.search(rf"\benum\s+{re.escape(enum_name)}\b[^{{]*\{{([\s\S]*?)\}}", source)
    if not match:
        raise ContractParseError(f"Missing C# enum {enum_name} in {source_desc}")
    values: dict[str, int] = {}
    for entry in match.group(1).split(","):
        cleaned = entry.strip()
        if not cleaned:
            continue
        item_match = re.fullmatch(r"([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.+)", cleaned)
        if not item_match:
            raise ContractParseError(
                f"Expected explicit value for enum member {cleaned!r} in {enum_name} ({source_desc})"
            )
        values[item_match.group(1)] = parse_cs_int(
            item_match.group(2), f"{source_desc}:{enum_name}.{item_match.group(1)}"
        )
    if not values:
        raise ContractParseError(f"Parsed zero members for enum {enum_name} in {source_desc}")
    return values


# ---------------------------------------------------------------------------
# Group 1: Bluetooth IPC (IOCTLs & Device Symbolic Links)
# ---------------------------------------------------------------------------

def _parse_c_ctl_code_expr(
    expr: str,
    helper_macros: dict[str, tuple[str, str]],
    source_desc: str,
) -> IoctlSpec:
    expanded = expr.strip()
    helper_match = re.fullmatch(r"([A-Za-z_][A-Za-z0-9_]*)\s*\(([^)]+)\)", expanded)
    if helper_match and helper_match.group(1) in helper_macros:
        param_name, body = helper_macros[helper_match.group(1)]
        arg = helper_match.group(2).strip()
        expanded = re.sub(rf"\b{re.escape(param_name)}\b", arg, body)

    ctl_match = re.fullmatch(
        r"CTL_CODE\s*\(\s*([^,]+?)\s*,\s*([^,]+?)\s*,\s*([^,]+?)\s*,\s*([^,]+?)\s*\)",
        expanded,
    )
    if not ctl_match:
        raise ContractParseError(f"Cannot parse CTL_CODE expression {expr!r} in {source_desc}")

    device_type = ctl_match.group(1).strip()
    function = parse_c_int(ctl_match.group(2), source_desc)
    method = ctl_match.group(3).strip()
    access = ctl_match.group(4).strip()
    return compute_ctl_code(device_type, function, method, access, source_desc)


def check_bluetooth_ipc(repo_root: Path) -> GroupResult:
    result = GroupResult("Bluetooth IPC (IOCTLs & Device Symbolic Links)")

    header_rel = "AmtPtpHidFilter/include/ControlDevice.h"
    c_dev_rel = "AmtPtpHidFilter/ControlDevice.c"
    cs_rel = "AmtPtpControlPanel.Shared/DeviceIpcClient.cs"

    header_src = join_c_line_continuations(strip_c_comments(read_text(repo_root, header_rel)))
    c_dev_src = strip_c_comments(read_text(repo_root, c_dev_rel))
    cs_src = strip_cs_comments(read_text(repo_root, cs_rel))

    # Parse C function-like helper macros (e.g., PTPFILTER_CTL_CODE(x)).
    helper_macros: dict[str, tuple[str, str]] = {}
    for match in re.finditer(
        r"^\s*#\s*define\s+([A-Za-z_][A-Za-z0-9_]*)\(([A-Za-z_][A-Za-z0-9_]*)\)\s+(.+)$",
        header_src,
        re.MULTILINE,
    ):
        helper_macros[match.group(1)] = (match.group(2), match.group(3).strip())

    c_defines = parse_c_defines(header_src, header_rel)

    # Verify C# CTL_CODE helper constants match standard Win32 values.
    cs_win32_consts = {
        "FILE_DEVICE_UNKNOWN": WIN32_DEVICE_TYPES["FILE_DEVICE_UNKNOWN"],
        "METHOD_BUFFERED": WIN32_METHODS["METHOD_BUFFERED"],
        "FILE_ANY_ACCESS": WIN32_ACCESS["FILE_ANY_ACCESS"],
        "FILE_WRITE_ACCESS": WIN32_ACCESS["FILE_WRITE_ACCESS"],
    }
    for const_name, expected_val in cs_win32_consts.items():
        actual_val = parse_cs_int_const(cs_src, "uint", const_name, cs_rel)
        result.checks += 1
        if actual_val != expected_val:
            result.errors.append(
                f"Bluetooth CTL_CODE constant {const_name}: Win32=0x{expected_val:X} != "
                f"C# ({cs_rel})=0x{actual_val:X}"
            )

    ioctl_pairs = [
        ("IOCTL_PTPFILTER_RELOAD_SETTINGS", "IOCTL_RELOAD_SETTINGS"),
        ("IOCTL_PTPFILTER_GET_BATTERY", "IOCTL_GET_BATTERY"),
        ("IOCTL_PTPFILTER_ACTUATE", "IOCTL_PTPFILTER_ACTUATE"),
    ]
    for c_name, cs_name in ioctl_pairs:
        c_macro_body = require_c_define(c_defines, c_name, header_rel)
        c_spec = _parse_c_ctl_code_expr(c_macro_body, helper_macros, f"{header_rel}:{c_name}")

        cs_match = re.findall(
            rf"\bstatic\s+readonly\s+uint\s+{re.escape(cs_name)}\s*=\s*"
            r"CTL_CODE\s*\(\s*([^,]+?)\s*,\s*([^,]+?)\s*,\s*([^,]+?)\s*,\s*([^,]+?)\s*\)\s*;",
            cs_src,
            re.DOTALL,
        )
        if len(cs_match) != 1:
            raise ContractParseError(
                f"Expected exactly 1 CTL_CODE definition for {cs_name} in {cs_rel}, found {len(cs_match)}"
            )
        dev_type, fn_expr, method, access = (part.strip() for part in cs_match[0])
        cs_spec = compute_ctl_code(
            dev_type,
            parse_cs_int(fn_expr, f"{cs_rel}:{cs_name}"),
            method,
            access,
            f"{cs_rel}:{cs_name}",
        )

        result.checks += 1
        if c_spec != cs_spec:
            result.errors.append(
                f"Bluetooth IOCTL mismatch for {c_name} <-> {cs_name}: "
                f"C ({header_rel})={c_spec.format()} != C# ({cs_rel})={cs_spec.format()}"
            )

    # Parse Bluetooth device symbolic links.
    symlink_pairs = [
        ("controlDeviceSymLink", "DefaultBluetoothDevicePath"),
        ("batteryDeviceSymLink", "DefaultBluetoothBatteryDevicePath"),
        ("hapticDeviceSymLink", "DefaultBluetoothHapticDevicePath"),
    ]
    dos_prefix = "\\DosDevices\\"
    win32_prefix = "\\\\.\\"
    for c_var, cs_const in symlink_pairs:
        c_matches = re.findall(
            rf"\bDECLARE_CONST_UNICODE_STRING\s*\(\s*{re.escape(c_var)}\s*,\s*(L\"(?:\\.|[^\"\\])*\")\s*\)",
            c_dev_src,
        )
        if len(c_matches) != 1:
            raise ContractParseError(
                f"Expected exactly 1 DECLARE_CONST_UNICODE_STRING for {c_var} in {c_dev_rel}, "
                f"found {len(c_matches)}"
            )
        c_raw_path = unescape_c_string(c_matches[0])
        if not c_raw_path.startswith(dos_prefix):
            raise ContractParseError(
                f"Expected {c_var} in {c_dev_rel} to start with {dos_prefix!r}, got {c_raw_path!r}"
            )
        c_link_name = c_raw_path[len(dos_prefix):]

        cs_raw_path = parse_cs_string_const(cs_src, cs_const, cs_rel)
        if not cs_raw_path.startswith(win32_prefix):
            raise ContractParseError(
                f"Expected {cs_const} in {cs_rel} to start with {win32_prefix!r}, got {cs_raw_path!r}"
            )
        cs_link_name = cs_raw_path[len(win32_prefix):]

        result.checks += 1
        if c_link_name != cs_link_name:
            result.errors.append(
                f"Bluetooth symlink mismatch for {c_var} <-> {cs_const}: "
                f"C ({c_dev_rel})={c_raw_path!r} ({c_link_name!r}) != "
                f"C# ({cs_rel})={cs_raw_path!r} ({cs_link_name!r})"
            )

    # Verify shared battery IOCTL v1 version & BatteryChargingState enum values.
    batt_hdr_rel = "common/include/BatteryProtocol.h"
    batt_defines = parse_c_defines(read_text(repo_root, batt_hdr_rel), batt_hdr_rel)

    c_ioctl_v1 = resolve_c_int_expr(
        require_c_define(batt_defines, "AMT_BATTERY_IOCTL_VERSION_1", batt_hdr_rel),
        batt_defines,
        f"{batt_hdr_rel}:AMT_BATTERY_IOCTL_VERSION_1",
    )
    cs_ioctl_v1 = parse_cs_int_const(cs_src, "byte", "BatteryIoctlVersion1", cs_rel)
    result.checks += 1
    if c_ioctl_v1 != cs_ioctl_v1:
        result.errors.append(
            f"Bluetooth battery IOCTL version mismatch: "
            f"C ({batt_hdr_rel}:AMT_BATTERY_IOCTL_VERSION_1)={c_ioctl_v1} != "
            f"C# ({cs_rel}:BatteryIoctlVersion1)={cs_ioctl_v1}"
        )

    cs_charging_enum = parse_cs_enum_values(cs_src, "BatteryChargingState", cs_rel)
    charging_state_pairs = [
        ("AMT_BATTERY_CHARGING_UNKNOWN", "Unknown"),
        ("AMT_BATTERY_CHARGING_DISCHARGING", "Discharging"),
        ("AMT_BATTERY_CHARGING_CHARGING", "Charging"),
        ("AMT_BATTERY_CHARGING_CHARGED", "Charged"),
    ]
    for c_macro, cs_member in charging_state_pairs:
        c_val = resolve_c_int_expr(
            require_c_define(batt_defines, c_macro, batt_hdr_rel),
            batt_defines,
            f"{batt_hdr_rel}:{c_macro}",
        )
        if cs_member not in cs_charging_enum:
            raise ContractParseError(f"Missing BatteryChargingState.{cs_member} in {cs_rel}")
        cs_val = cs_charging_enum[cs_member]
        result.checks += 1
        if c_val != cs_val:
            result.errors.append(
                f"BatteryChargingState mismatch for {c_macro} <-> BatteryChargingState.{cs_member}: "
                f"C ({batt_hdr_rel})={c_val} != C# ({cs_rel})={cs_val}"
            )

    return result


# ---------------------------------------------------------------------------
# Group 2: USB Named-Pipe IPC
# ---------------------------------------------------------------------------

def check_usb_pipe_ipc(repo_root: Path) -> GroupResult:
    result = GroupResult("USB Named-Pipe IPC (Pipes, Opcodes & Status Bytes)")

    c_rel = "AmtPtpDeviceUsbUm/ControlPanel.c"
    cs_rel = "AmtPtpControlPanel.Shared/DeviceIpcClient.cs"

    c_defines = parse_c_defines(read_text(repo_root, c_rel), c_rel)
    cs_src = strip_cs_comments(read_text(repo_root, cs_rel))

    pipe_prefix = "\\\\.\\pipe\\"
    pipe_pairs = [
        ("CONTROLPANEL_PIPE_NAME", "DefaultPipeName"),
        ("CONTROLPANEL_BATTERY_PIPE_NAME", "DefaultBatteryPipeName"),
    ]
    for c_macro, cs_const in pipe_pairs:
        c_full_name = unescape_c_string(require_c_define(c_defines, c_macro, c_rel))
        if not c_full_name.startswith(pipe_prefix):
            raise ContractParseError(
                f"Expected {c_macro} in {c_rel} to start with {pipe_prefix!r}, got {c_full_name!r}"
            )
        c_pipe_name = c_full_name[len(pipe_prefix):]
        cs_pipe_name = parse_cs_string_const(cs_src, cs_const, cs_rel)

        result.checks += 1
        if c_pipe_name != cs_pipe_name:
            result.errors.append(
                f"USB pipe name mismatch for {c_macro} <-> {cs_const}: "
                f"C ({c_rel})={c_pipe_name!r} != C# ({cs_rel})={cs_pipe_name!r}"
            )

    byte_pairs = [
        ("CONTROLPANEL_CMD_RELOAD_SETTINGS", "CmdReloadSettings"),
        ("CONTROLPANEL_CMD_GET_BATTERY_LEVEL", "CmdGetBattery"),
        ("CONTROLPANEL_CMD_ACTUATE", "CmdActuate"),
        ("CONTROLPANEL_STATUS_OK", "StatusOk"),
        ("CONTROLPANEL_STATUS_FAIL", "StatusFail"),
        ("CONTROLPANEL_STATUS_UNKNOWN", "StatusUnknown"),
    ]
    for c_macro, cs_const in byte_pairs:
        c_val = resolve_c_int_expr(require_c_define(c_defines, c_macro, c_rel), c_defines, f"{c_rel}:{c_macro}")
        cs_val = parse_cs_int_const(cs_src, "byte", cs_const, cs_rel)

        result.checks += 1
        if c_val != cs_val:
            result.errors.append(
                f"USB pipe byte mismatch for {c_macro} <-> {cs_const}: "
                f"C ({c_rel})=0x{c_val:02X} != C# ({cs_rel})=0x{cs_val:02X}"
            )

    batt_hdr_rel = "common/include/BatteryProtocol.h"
    batt_defines = parse_c_defines(read_text(repo_root, batt_hdr_rel), batt_hdr_rel)
    c_pipe_v1 = resolve_c_int_expr(
        require_c_define(batt_defines, "AMT_BATTERY_PIPE_VERSION_1", batt_hdr_rel),
        batt_defines,
        f"{batt_hdr_rel}:AMT_BATTERY_PIPE_VERSION_1",
    )
    cs_pipe_v1 = parse_cs_int_const(cs_src, "byte", "BatteryProtocolVersion1", cs_rel)
    result.checks += 1
    if c_pipe_v1 != cs_pipe_v1:
        result.errors.append(
            f"USB battery pipe protocol version mismatch: "
            f"C ({batt_hdr_rel}:AMT_BATTERY_PIPE_VERSION_1)=0x{c_pipe_v1:02X} != "
            f"C# ({cs_rel}:BatteryProtocolVersion1)=0x{cs_pipe_v1:02X}"
        )

    return result


# ---------------------------------------------------------------------------
# Group 3: Registry Value Names & Default Fallbacks
# ---------------------------------------------------------------------------

def _parse_c_setting_reads(
    source: str,
    call_pattern: re.Pattern[str],
    macros: dict[str, str | object],
    source_desc: str,
) -> dict[str, int]:
    values: dict[str, int] = {}
    for match in call_pattern.finditer(source):
        name = unescape_c_string(match.group(1))
        raw_default = match.group(2).strip()
        resolved = normalize_dword(
            resolve_c_int_expr(raw_default, macros, f"{source_desc}:{name}"),
            f"{source_desc}:{name}",
        )
        if name in values and values[name] != resolved:
            raise ContractParseError(
                f"Conflicting defaults for setting {name!r} in {source_desc}: "
                f"0x{values[name]:08X} vs 0x{resolved:08X}"
            )
        values[name] = resolved
    return values


def _parse_trackpad_settings_defaults(cs_src: str, source_desc: str) -> dict[str, int]:
    class_match = re.search(
        r"\bclass\s+TrackpadSettings\b[^{]*\{([\s\S]*?)\bpublic\s+TrackpadSettings\s+Clone\s*\(",
        cs_src,
    )
    if not class_match:
        raise ContractParseError(f"Cannot locate TrackpadSettings fields in {source_desc}")
    body = class_match.group(1)

    defaults: dict[str, int] = {}
    for match in re.finditer(r"\bpublic\s+int\s+([A-Za-z_][A-Za-z0-9_]*)\s*(?:=\s*([^;]+))?;", body):
        name = match.group(1)
        expr = match.group(2)
        raw_val = 0 if expr is None else parse_cs_int(expr, f"{source_desc}:TrackpadSettings.{name}")
        defaults[name] = normalize_dword(raw_val, f"{source_desc}:TrackpadSettings.{name}")

    if not defaults:
        raise ContractParseError(f"Parsed zero TrackpadSettings fields in {source_desc}")
    return defaults


def _parse_settings_value_names(cs_src: str, source_desc: str) -> list[str]:
    match = re.search(r"\bValueNames\s*=\s*\{([\s\S]*?)\};", cs_src)
    if not match:
        raise ContractParseError(f"Cannot locate SettingsService.ValueNames in {source_desc}")
    names = [unescape_cs_string(raw) for raw in re.findall(r'"(?:\\.|[^"\\])*"', match.group(1))]
    if not names:
        raise ContractParseError(f"Parsed zero entries in SettingsService.ValueNames in {source_desc}")
    return names


def check_registry_settings(repo_root: Path) -> GroupResult:
    result = GroupResult("Registry Settings (Value Names & Default Fallbacks)")

    usb_dev_rel = "AmtPtpDeviceUsbUm/Device.c"
    usb_cp_rel = "AmtPtpDeviceUsbUm/ControlPanel.c"
    bt_hdr_rel = "AmtPtpHidFilter/include/Driver.h"
    bt_drv_rel = "AmtPtpHidFilter/Driver.c"
    bt_ctl_rel = "AmtPtpHidFilter/ControlDevice.c"
    tfd_rel = "common/ThreeFingerDrag.h"
    cs_rel = "AmtPtpControlPanel.WinUI3/SettingsService.cs"

    tfd_macros = parse_c_defines(read_text(repo_root, tfd_rel), tfd_rel)
    require_c_define(tfd_macros, "TFD_DEFAULT_RELEASE_DELAY_MS", tfd_rel)

    usb_dev_src = read_text(repo_root, usb_dev_rel)
    usb_macros = {**tfd_macros, **parse_c_defines(usb_dev_src, usb_dev_rel)}
    usb_defaults = _parse_c_setting_reads(
        strip_c_comments(usb_dev_src),
        re.compile(r"\bReadSettingValueFromKey\s*\(\s*[^,]+,\s*(L\"(?:\\.|[^\"\\])*\")\s*,\s*([^)]+)\)"),
        usb_macros,
        usb_dev_rel,
    )
    usb_cp_defaults = _parse_c_setting_reads(
        strip_c_comments(read_text(repo_root, usb_cp_rel)),
        re.compile(r"\bReadSettingValue\s*\(\s*(L\"(?:\\.|[^\"\\])*\")\s*,\s*([^)]+)\)"),
        usb_macros,
        usb_cp_rel,
    )
    usb_defaults.update(usb_cp_defaults)

    bt_hdr_macros = parse_c_defines(read_text(repo_root, bt_hdr_rel), bt_hdr_rel)
    for req_macro in ("PTP_DEFAULT_FEEDBACK_CLICK", "PTP_DEFAULT_FEEDBACK_RELEASE"):
        require_c_define(bt_hdr_macros, req_macro, bt_hdr_rel)
    bt_macros = {**tfd_macros, **bt_hdr_macros}

    bt_read_re = re.compile(r"\bPtpFilterReadSettingValue\s*\(\s*(L\"(?:\\.|[^\"\\])*\")\s*,\s*([^)]+)\)")
    bt_defaults = _parse_c_setting_reads(
        strip_c_comments(read_text(repo_root, bt_drv_rel)),
        bt_read_re,
        bt_macros,
        bt_drv_rel,
    )
    bt_ctl_defaults = _parse_c_setting_reads(
        strip_c_comments(read_text(repo_root, bt_ctl_rel)),
        bt_read_re,
        bt_macros,
        bt_ctl_rel,
    )
    bt_defaults.update(bt_ctl_defaults)

    cs_src = strip_cs_comments(read_text(repo_root, cs_rel))
    cs_defaults = _parse_trackpad_settings_defaults(cs_src, cs_rel)
    cs_value_names = _parse_settings_value_names(cs_src, cs_rel)

    if len(cs_value_names) != len(set(cs_value_names)):
        raise ContractParseError(f"Duplicate entries in SettingsService.ValueNames in {cs_rel}")

    cs_name_set = set(cs_value_names)
    cs_field_set = set(cs_defaults.keys())
    usb_name_set = set(usb_defaults.keys())
    bt_name_set = set(bt_defaults.keys())

    # Verify all four registry value name sets match exactly.
    name_sets = [
        (f"C# ValueNames ({cs_rel})", cs_name_set),
        (f"C# TrackpadSettings ({cs_rel})", cs_field_set),
        (f"USB driver ({usb_dev_rel}, {usb_cp_rel})", usb_name_set),
        (f"Bluetooth driver ({bt_drv_rel}, {bt_ctl_rel})", bt_name_set),
    ]
    all_names = sorted(cs_name_set | cs_field_set | usb_name_set | bt_name_set)
    result.checks += 1
    for label, names in name_sets:
        missing = sorted(set(all_names) - names)
        if missing:
            result.errors.append(f"Registry value name set mismatch: {label} is missing {missing}")

    # Verify default fallback values across USB, Bluetooth, and C# for every setting.
    for setting_name in all_names:
        if setting_name not in usb_defaults or setting_name not in bt_defaults or setting_name not in cs_defaults:
            continue
        usb_val = usb_defaults[setting_name]
        bt_val = bt_defaults[setting_name]
        cs_val = cs_defaults[setting_name]
        result.checks += 1
        if not (usb_val == bt_val == cs_val):
            result.errors.append(
                f"Registry default mismatch for {setting_name}: "
                f"USB=0x{usb_val:08X} ({usb_val}), "
                f"Bluetooth=0x{bt_val:08X} ({bt_val}), "
                f"C# ({cs_rel})=0x{cs_val:08X} ({cs_val})"
            )

    return result


# ---------------------------------------------------------------------------
# Group 4: HID Vendor Usage Page & Per-Finger Vendor Usages
# ---------------------------------------------------------------------------

def _parse_vendor_descriptor_block(desc_src: str, source_desc: str) -> tuple[int, list[int]]:
    cleaned = join_c_line_continuations(strip_c_comments(desc_src))
    macro_match = re.search(
        r"^\s*#\s*define\s+AAPL_MAGIC_TRACKPAD2_PTP_FINGER_EXTRAS\s+(.+)$",
        cleaned,
        re.MULTILINE,
    )
    if not macro_match:
        raise ContractParseError(f"Missing AAPL_MAGIC_TRACKPAD2_PTP_FINGER_EXTRAS in {source_desc}")
    body = macro_match.group(1)

    vendor_match = re.search(
        r"\bUSAGE_PAGE_1\s*,\s*([^,\s]+)\s*,\s*([^,\s]+)\s*,([\s\S]*?)\bINPUT\s*,",
        body,
    )
    if not vendor_match:
        raise ContractParseError(
            f"Cannot locate USAGE_PAGE_1 vendor block in AAPL_MAGIC_TRACKPAD2_PTP_FINGER_EXTRAS ({source_desc})"
        )

    page_lo = parse_c_int(vendor_match.group(1), f"{source_desc}:USAGE_PAGE_1.lo")
    page_hi = parse_c_int(vendor_match.group(2), f"{source_desc}:USAGE_PAGE_1.hi")
    vendor_page = page_lo | (page_hi << 8)

    vendor_body = vendor_match.group(3)
    count_match = re.search(r"\bREPORT_COUNT\s*,\s*([^,\s]+)", vendor_body)
    if not count_match:
        raise ContractParseError(f"Missing REPORT_COUNT in vendor block ({source_desc})")
    report_count = parse_c_int(count_match.group(1), f"{source_desc}:REPORT_COUNT")

    usages = [
        parse_c_int(u, f"{source_desc}:USAGE")
        for u in re.findall(r"\bUSAGE\s*,\s*([^,\s]+)", vendor_body)
    ]
    if len(usages) != report_count:
        raise ContractParseError(
            f"Vendor block REPORT_COUNT ({report_count}) != number of USAGE entries ({len(usages)}) "
            f"in {source_desc}"
        )
    return vendor_page, usages


def _parse_ptp_contact_vendor_fields(proto_src: str, source_desc: str) -> list[str]:
    cleaned = strip_c_comments(proto_src)
    struct_match = re.search(
        r"typedef\s+struct\s+_PTP_CONTACT_MT2\s*\{([\s\S]*?)\}\s*PTP_CONTACT_MT2\b",
        cleaned,
    )
    if not struct_match:
        raise ContractParseError(f"Missing struct _PTP_CONTACT_MT2 in {source_desc}")
    body = struct_match.group(1)

    # Extract trailing non-bitfield UCHAR fields (vendor extras after Pressure).
    fields = re.findall(r"\bUCHAR\s+([A-Za-z_][A-Za-z0-9_]*)\s*;", body)
    if not fields:
        raise ContractParseError(f"No UCHAR vendor fields found in _PTP_CONTACT_MT2 ({source_desc})")
    return fields


def check_hid_vendor_usages(repo_root: Path) -> GroupResult:
    result = GroupResult("HID Vendor Usages (Descriptor <-> TouchpadReader)")

    desc_rel = "common/include/MagicTrackpad2Descriptor.h"
    proto_rel = "common/include/PtpProtocol.h"
    cs_rel = "AmtPtpControlPanel.WinUI3/TouchpadReader.cs"

    vendor_page, vendor_usages = _parse_vendor_descriptor_block(read_text(repo_root, desc_rel), desc_rel)
    contact_fields = _parse_ptp_contact_vendor_fields(read_text(repo_root, proto_rel), proto_rel)

    if len(vendor_usages) != len(contact_fields):
        raise ContractParseError(
            f"Vendor usage count ({len(vendor_usages)}) in {desc_rel} != "
            f"PTP_CONTACT_MT2 UCHAR field count ({len(contact_fields)}) in {proto_rel}"
        )

    c_usage_by_field = dict(zip(contact_fields, vendor_usages))
    cs_src = strip_cs_comments(read_text(repo_root, cs_rel))

    cs_page = parse_cs_int_const(cs_src, "ushort", "PageVendor", cs_rel)
    result.checks += 1
    if vendor_page != cs_page:
        result.errors.append(
            f"HID vendor usage page mismatch: C ({desc_rel})=0x{vendor_page:04X} != "
            f"C# ({cs_rel}:PageVendor)=0x{cs_page:04X}"
        )

    usage_pairs = [
        ("TouchMajor", "VendorTouchMajor"),
        ("TouchMinor", "VendorTouchMinor"),
        ("Orientation", "VendorOrientation"),
        ("Finger", "VendorFingerType"),
    ]
    for c_field, cs_const in usage_pairs:
        if c_field not in c_usage_by_field:
            raise ContractParseError(
                f"Missing vendor field {c_field!r} in _PTP_CONTACT_MT2 ({proto_rel})"
            )
        c_usage = c_usage_by_field[c_field]
        cs_usage = parse_cs_int_const(cs_src, "ushort", cs_const, cs_rel)

        result.checks += 1
        if c_usage != cs_usage:
            result.errors.append(
                f"HID vendor usage mismatch for {c_field} <-> {cs_const}: "
                f"C ({desc_rel})=0x{c_usage:02X} != C# ({cs_rel})=0x{cs_usage:02X}"
            )

    return result


def verify_all_contracts(repo_root: Path) -> list[GroupResult]:
    checks = [
        check_bluetooth_ipc,
        check_usb_pipe_ipc,
        check_registry_settings,
        check_hid_vendor_usages,
    ]
    results: list[GroupResult] = []
    for check_fn in checks:
        try:
            results.append(check_fn(repo_root))
        except ContractParseError as exc:
            results.append(GroupResult(name=check_fn.__name__, checks=0, errors=[f"Parse error: {exc}"]))
    return results


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Verify cross-module C driver <-> C# Control Panel protocol contracts."
    )
    parser.add_argument(
        "--repo-root",
        type=Path,
        default=Path(__file__).resolve().parent.parent,
        help="Path to the repository root (defaults to parent of tools/).",
    )
    args = parser.parse_args(argv)

    results = verify_all_contracts(args.repo_root.resolve())
    failed = False
    for group in results:
        status = "PASS" if group.ok else "FAIL"
        print(f"[{status}] {group.name} ({group.checks} checks)")
        if not group.ok:
            failed = True
            for err in group.errors:
                print(f"  ERROR: {err}", file=sys.stderr)

    if failed:
        print("Cross-module protocol contract verification FAILED.", file=sys.stderr)
        return 1

    total_checks = sum(g.checks for g in results)
    print(f"All {len(results)} contract groups passed ({total_checks} checks).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
