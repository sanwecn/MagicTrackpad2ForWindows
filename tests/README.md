# Magic Trackpad 2 Shared Protocol & Descriptor Tests

Host-side C comparison tests validating `common/include/` against both driver transports (`AmtPtpDeviceUsbUm` USB and `AmtPtpHidFilter` Bluetooth).

## What is tested
- **Generated HID descriptor bytes**: Compiles both `AmtPtpDeviceUsbUm/include/StaticHidRegistry.h` (USB, 822 bytes) and `AmtPtpHidFilter/include/Metadata/StaticHidRegistry.h` (Bluetooth, 799 bytes) against `common/include/` and compares every byte against golden pre-refactor descriptors, plus `DEFAULT_PTP_HQA_BLOB` (256 bytes), HID descriptor `wReportLength`, `DEVICE_VID`, and driver-specific `DEVICE_VERSION` (`0x01` USB / `0x100` Bluetooth).
- **Struct packing**: Verifies `PTP_CONTACT_MT2`, `PTP_REPORT_MT2`, legacy `PTP_CONTACT`, `TRACKPAD_FINGER_TYPE5`, `TRACKPAD_REPORT_TYPE5`, `TRACKPAD_COMBINED_REPORT_TYPE5`, and `MOUSE_REPORT` sizes across both transport include graphs.
- **Decoder differential & behavioral tests for both transports**: Compares `AmtPtpMt2DecodeContacts` against a verbatim reference implementation of the pre-refactor driver loop and asserts explicit outputs for:
  - 13-bit signed coordinate decoding, Y negation, and axis clamping
  - Per-contact pressure, `MechanicalForce` summation, ellipse `Width`/`Height` (`AmtPtpIsqrt`, `AmtPtpMt2ContactBox`), and vendor extras
  - `InvertMovement` (including out-of-range clamping and interaction with pointer lock)
  - `IgnoreNearFingers`, `PalmRejection`, and `IgnoreButtonFinger`
  - Pointer-lock activation (`StopPressure`, `StopSize`, `IgnoreButtonFinger`) and release (`TipSwitch == 0`)
  - Missing slots (partial absence and 0-contact frames) and `AMT_MT2_RELEASED_SLOTS` reporting
  - Contact ID reuse after both missing-slot release and explicit lift (verifying no stale locked coordinates)
  - More than 5 raw fingers (`raw_n > 5`: clamping `ContactCount` to 5, summing `MechanicalForce` over the first 5 contacts, and preserving pointer-lock state for slots present at index `>= 5`)
  - Exhaustive 16-combination settings matrix across USB (`TRACKPAD_COMBINED_REPORT_TYPE5`) and Bluetooth (`0x31` / `0x02` mouse-stripped) framing
- **HID read request pool (`hid_read_pool_test`)**: Compiles `AmtPtpHidFilter/Device.c` and `AmtPtpHidFilter/Input.c` directly against `tests/wdf_shims/` and checks `OwnerMask` across all slots and `OutstandingTransportReads` after each case:
  - Delayed completion at steady-state depth 2 (1,250 reports = 10s @ 125 Hz) with zero dynamic allocations/deletions
  - Cross-thread delayed completion racing with `WdfRequestSend` unwind
  - Inline (synchronous) completion, HIDCLASS re-entrancy, and immediate slot reuse
  - `WdfRequestSend` failure, `WdfIoTargetFormatRequestForInternalIoctl` failure, and `WdfRequestReuse` failure on both pooled and lookaside fallback paths
  - Cancellation during `PtpFilterDeviceD0Exit` / removal (pooled + overflow fallback + unwind race + recovery work-item no-op)
  - Partial (`2/4`, `3/4`) and zero (`0/4`) pool allocation fallback
  - Multi-threaded concurrent issue/completion stress (compatible with ASan/UBSan and TSan)

## Running

### Linux / macOS / MSYS2 (GCC or Clang)
```bash
make -C tests test
make -C tests clean && make -C tests CC=clang test
make -C tests clean && make -C tests CFLAGS="-std=c11 -Wall -Wextra -Werror -O1 -g -fsanitize=address,undefined" test
make -C tests clean && make -C tests CFLAGS="-std=c11 -Wall -Wextra -Werror -O1 -g -fsanitize=thread" test
```

### Windows (MSVC Developer Command Prompt)
```cmd
cd tests
cl /nologo /W4 /WX /std:c11 /I..\AmtPtpDeviceUsbUm\include /I..\common\include /Iwin_shims /c usb_descriptor_tu.c
cl /nologo /W4 /WX /std:c11 /I..\AmtPtpHidFilter\include /I..\common\include /Iwin_shims /c bt_descriptor_tu.c
cl /nologo /W4 /WX /std:c11 /I..\common\include /Iwin_shims /c mt2_protocol_test.c
link /nologo /OUT:mt2_protocol_test.exe usb_descriptor_tu.obj bt_descriptor_tu.obj mt2_protocol_test.obj
mt2_protocol_test.exe
```
