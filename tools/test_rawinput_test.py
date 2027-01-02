"""Unit tests for tools/rawinput_test.py Bluetooth raw report parsing."""

from __future__ import annotations

import sys
import unittest
from pathlib import Path

TOOLS_DIR = Path(__file__).resolve().parent
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import rawinput_test  # noqa: E402


def _pack_bt_contact(
    x: int,
    y: int,
    *,
    finger: int = 1,
    state: int = 4,
    touch_maj: int = 20,
    touch_min: int = 15,
    size: int = 12,
    pressure: int = 50,
    extra: int = 0x80,
) -> bytes:
    """Pack a single 9-byte TRACKPAD_FINGER_TYPE5 record."""
    word = (
        (x & 0x1FFF)
        | ((y & 0x1FFF) << 13)
        | ((finger & 0x07) << 26)
        | ((state & 0x07) << 29)
    )
    return word.to_bytes(4, "little") + bytes([touch_maj, touch_min, size, pressure, extra])


def _pack_bt_report(
    contacts: list[bytes],
    *,
    report_id: int = rawinput_test.RID_RAW_BT,
    button: int = 0,
    trailing: bytes = b"",
) -> bytes:
    """Pack a 0x31 Bluetooth raw multitouch report."""
    header = bytes([report_id, button & 0x01, 0x00, 0x00])
    return header + b"".join(contacts) + trailing


class ParseRawBtTests(unittest.TestCase):
    def test_sign_extend_13_boundaries(self) -> None:
        cases = [
            (0x0000, 0),
            (0x0001, 1),
            (0x0FFF, 4095),
            (0x1000, -4096),
            (0x1FFF, -1),
            (-3678 & 0x1FFF, -3678),
            (-2479 & 0x1FFF, -2479),
        ]
        for raw_val, expected in cases:
            with self.subTest(raw_val=hex(raw_val)):
                self.assertEqual(rawinput_test._sign_extend_13(raw_val), expected)

    def test_four_quadrants_and_boundary_coordinates(self) -> None:
        cases = [
            # Negative-negative (Q3) and calibrated minima
            (-3678, -2479, 0, 4958),
            (-1500, -1000, 2178, 3479),
            (-1, -1, 3677, 2480),
            # Origin
            (0, 0, 3678, 2479),
            # Positive-positive (Q1) and calibrated maxima (y clamped to 0)
            (1500, 1000, 5178, 1479),
            (3934, 2586, 7612, 0),
            # Mixed quadrants (Q2 and Q4)
            (-1500, 1000, 2178, 1479),
            (1500, -1000, 5178, 3479),
            # 13-bit two's complement extremes with non-negative clamping
            (-4096, -4096, 0, 6575),
            (4095, 4095, 7773, 0),
            (-4096, 4095, 0, 0),
            (4095, -4096, 7773, 6575),
        ]
        for raw_x, raw_y, expected_x, expected_y in cases:
            with self.subTest(raw_x=raw_x, raw_y=raw_y):
                buf = _pack_bt_report([_pack_bt_contact(raw_x, raw_y)])
                rep = rawinput_test.parse_raw_bt(buf)
                self.assertIsNotNone(rep)
                self.assertEqual(rep["source"], "0x31")
                self.assertEqual(rep["count"], 1)
                ct = rep["contacts"][0]
                self.assertEqual(ct["x"], expected_x)
                self.assertEqual(ct["y"], expected_y)

    def test_extra_byte_id_reserved_bit_and_orientation(self) -> None:
        # Regression case from repro log: extra=0xB3 (0b1011_0011) -> id=3, reserved=1, orient=5
        rep = rawinput_test.parse_raw_bt(_pack_bt_report([_pack_bt_contact(0, 0, extra=0xB3)]))
        self.assertIsNotNone(rep)
        ct = rep["contacts"][0]
        self.assertEqual(ct["id"], 3)
        self.assertEqual(ct["orient"], 5)

        # Verify all 256 possible byte values match TRACKPAD_FINGER_TYPE5 layout:
        # bits 0..3 = Id, bit 4 = reserved (ignored), bits 5..7 = Orientation
        for slot_id in range(16):
            for reserved in (0, 1):
                for orient in range(8):
                    extra = (orient << 5) | (reserved << 4) | slot_id
                    rep = rawinput_test.parse_raw_bt(_pack_bt_report([_pack_bt_contact(0, 0, extra=extra)]))
                    self.assertIsNotNone(rep)
                    ct = rep["contacts"][0]
                    self.assertEqual(ct["id"], slot_id)
                    self.assertEqual(ct["orient"], orient)

    def test_multi_contact_non_sequential_slots_and_metadata(self) -> None:
        contacts = [
            _pack_bt_contact(
                -1500,
                -1000,
                finger=2,
                state=4,
                touch_maj=30,
                touch_min=18,
                size=22,
                pressure=85,
                extra=(5 << 5) | (1 << 4) | 7,
            ),
            _pack_bt_contact(
                1500,
                1000,
                finger=1,
                state=2,
                touch_maj=12,
                touch_min=10,
                size=8,
                pressure=10,
                extra=(0 << 5) | (0 << 4) | 2,
            ),
            _pack_bt_contact(
                -1,
                2586,
                finger=4,
                state=5,
                touch_maj=40,
                touch_min=25,
                size=31,
                pressure=120,
                extra=(7 << 5) | (1 << 4) | 14,
            ),
        ]
        rep = rawinput_test.parse_raw_bt(_pack_bt_report(contacts, button=1))
        self.assertIsNotNone(rep)
        self.assertEqual(rep["count"], 3)
        self.assertEqual(rep["button"], 1)
        self.assertEqual(rep["source"], "0x31")

        c0, c1, c2 = rep["contacts"]
        self.assertEqual((c0["id"], c0["orient"], c0["x"], c0["y"]), (7, 5, 2178, 3479))
        self.assertEqual((c0["finger"], c0["state"], c0["tipswitch"]), (2, 4, 1))
        self.assertEqual((c0["touch_maj"], c0["touch_min"], c0["size"], c0["pressure"]), (30, 18, 22, 85))

        self.assertEqual((c1["id"], c1["orient"], c1["x"], c1["y"]), (2, 0, 5178, 1479))
        self.assertEqual((c1["finger"], c1["state"], c1["tipswitch"]), (1, 2, 0))

        self.assertEqual((c2["id"], c2["orient"], c2["x"], c2["y"]), (14, 7, 3677, 0))
        self.assertEqual((c2["finger"], c2["state"], c2["tipswitch"]), (4, 5, 1))

    def test_invalid_headers_short_frames_and_trailing_padding(self) -> None:
        self.assertIsNone(rawinput_test.parse_raw_bt(b""))
        self.assertIsNone(rawinput_test.parse_raw_bt(None))
        # Wrong report ID
        self.assertIsNone(
            rawinput_test.parse_raw_bt(_pack_bt_report([_pack_bt_contact(0, 0)], report_id=0x05))
        )
        # Header shorter than 4 bytes
        self.assertIsNone(rawinput_test.parse_raw_bt(b"\x31\x00\x00"))
        # Header only / incomplete 9-byte contact
        self.assertIsNone(rawinput_test.parse_raw_bt(b"\x31\x00\x00\x00"))
        self.assertIsNone(rawinput_test.parse_raw_bt(b"\x31\x00\x00\x00" + b"\x00" * 8))

        # Complete contact followed by <9 bytes trailing padding parses the complete contact only
        padded = _pack_bt_report(
            [_pack_bt_contact(-3678, -2479, extra=0xB3)],
            trailing=b"\xDE\xAD\xBE\xEF",
        )
        rep = rawinput_test.parse_raw_bt(padded)
        self.assertIsNotNone(rep)
        self.assertEqual(rep["count"], 1)
        self.assertEqual(len(rep["contacts"]), 1)
        self.assertEqual(rep["contacts"][0]["id"], 3)
        self.assertEqual(rep["contacts"][0]["orient"], 5)
        self.assertEqual((rep["contacts"][0]["x"], rep["contacts"][0]["y"]), (0, 4958))


if __name__ == "__main__":
    unittest.main()
