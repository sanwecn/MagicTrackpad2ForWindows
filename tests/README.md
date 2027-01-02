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
- **HID read request pool & power lifecycle (`hid_read_pool_test`)**: Compiles `AmtPtpHidFilter/Device.c`, `Input.c`, `ControlDevice.c`, and `Battery.c` directly against `tests/wdf_shims/` and checks `OwnerMask` across all slots and `OutstandingTransportReads` after each case:
  - Delayed completion at steady-state depth 2 (1,250 reports = 10s @ 125 Hz) with zero dynamic allocations/deletions
  - Cross-thread delayed completion racing with `WdfRequestSend` unwind
  - Inline (synchronous) completion, HIDCLASS re-entrancy, and immediate slot reuse
  - `WdfRequestSend` failure, `WdfIoTargetFormatRequestForInternalIoctl` failure, and `WdfRequestReuse` failure on both pooled and lookaside fallback paths
  - Cancellation during `PtpFilterDeviceD0Exit` / removal (pooled + overflow fallback + unwind race + recovery work-item no-op)
  - Partial (`2/4`, `3/4`) and zero (`0/4`) pool allocation fallback
  - Multi-threaded concurrent issue/completion stress (compatible with ASan/UBSan and TSan)
  - Haptic target restart failure (`WdfIoTargetStart` failing only for `HapticIoTarget`): verifies `PtpFilterSelfManagedIoRestart` succeeds, stale battery samples return `STATUS_DEVICE_NOT_READY`, fresh battery samples return `STATUS_SUCCESS`, `IOCTL_PTPFILTER_ACTUATE` returns `STATUS_DEVICE_NOT_CONNECTED`, and a subsequent clean resume restores actuation (with burst rejection via `STATUS_DEVICE_BUSY`) and battery sampling
- **Haptic settings reload, removal/reconnect & power-transition coordination (`haptic_reload_test`)**: Compiles `AmtPtpHidFilter/Device.c` and `AmtPtpHidFilter/ControlDevice.c` directly against `tests/wdf_shims/` and verifies:
  - Slow settings reload does not block `IOCTL_PTPFILTER_GET_BATTERY`
  - Two concurrent reloads serialize via `ReloadLock` with zero interleaved click/release writes or torn pairs
  - Simultaneous reload + suspend (`PtpFilterSelfManagedIoSuspend`) cancels in-flight reload promptly, unpublishes `HapticTrackpad` (gating actuation as well as reload), and guarantees zero feature writes cross `PowerEpoch` boundaries
  - Simultaneous reload + suspend/disconnect (`PtpFilterSelfManagedIoCleanup` + `PtpFilterEvtDeviceContextCleanup`) with zero UAF
  - Failed init / failed restart (`WdfIoTargetStart` failure) cannot admit reload or actuation I/O while battery reads and `#46` three-finger drag reset remain independent, and subsequent successful restart recovers
  - Deterministic rejected-release harness (`TestAbortedReloadOnRejectedReleaseNotOverlap`): click completes, suspend purges `HapticIoTarget`, release is rejected on the purged target as an aborted transaction, and post-resume reload succeeds cleanly
  - Removal/reconnect lifecycle: verifies `PtpFilterEvtDeviceContextCleanup` tears down both `ControlDevice` and `BatteryDevice` (`#49`) via `PtpFilterDeleteControlDevice`, and reconnecting a second trackpad recreates both endpoints cleanly with working reload, battery reads, actuation, and `#46` three-finger drag settings/reset
  - New Apply while recovery is waiting: verifies both failed and successful Apply calls before `PtpFilterRecoveryTimerCallback` fires, followed by deferred `PtpFilterHapticWorkItemCallback` applying the new coherent settings and skipping redundant writes on a subsequent identical Apply
  - Stale recovery & initialization read rejection (`TestStaleRecoveryAndInitReadRejectedAcrossNewerReload`): pauses `PtpFilterConfigureMultiTouch` (`Device.c:1059`) and `PtpFilterSelfManagedIoInit` (`Device.c:523`) after reading generation 31 and before acquiring `HapticLock` to publish while a real `IOCTL_PTPFILTER_RELOAD_SETTINGS` completes generation 32 + updated drag settings, verifying stale reads are rejected, final applied haptic pair and drag settings stay current, and transport recovery completes `0xF1` without blocking on slow `0xF2` feature writes
  - Multi-threaded stress across reloads, actuation, battery, suspend/resume, failed restart, and disconnect/reconnect (compatible with ASan/UBSan and TSan)
- **HID feature report validation (`hid_feature_test`)**: Compiles `AmtPtpHidFilter/Hid.c` directly against `tests/wdf_shims/` and verifies `PtpFilterGetHidFeatures` and `PtpFilterSetHidFeatures` reject short IOCTL buffers (`STATUS_BUFFER_TOO_SMALL`), NULL `Irp->UserBuffer` (`STATUS_INVALID_DEVICE_REQUEST`), NULL `reportBuffer` (`STATUS_INVALID_PARAMETER`), and undersized `reportBufferLen` (0, 1, and `sizeof(report) - 1` bytes, returning `STATUS_INVALID_BUFFER_SIZE` with `Information == 0`) while handling valid `REPORTID_DEVICE_CAPS`, `REPORTID_PTPHQA`, `REPORTID_REPORTMODE`, and `REPORTID_FUNCSWITCH` packets and rejecting unsupported report IDs (`STATUS_NOT_SUPPORTED`) cleanly under ASan/UBSan.

## Shared Host-Side Runtime Shims

Both driver transports use a single shared host-side fake runtime rather than duplicating WDF/Win32/NT stubs or `#include`-ing driver `.c` files into tests:

- **USB UMDF (`tests/usb_umdf_shims/`)**:
  - Provides unified UMDF/Win32/WDF headers (`driver.h`, `sddl.h`, and WPP `.tmh` shims) plus `usb_fake_runtime.h` and `usb_fake_runtime.c`.
  - `AmtPtpDeviceUsbUm/Device.c`, `Hid.c`, `InputInterrupt.c`, and `ControlPanel.c` are compiled as separate translation units against the real `AmtPtpDeviceUsbUm/include/Device.h` and linked with `usb_fake_runtime.o`.
  - Every USB test (`usb_input_interrupt_test`, `usb_input_concurrency_test`, `usb_power_recovery_test`, `test_control_panel_pipe`) resets runtime state via `UsbFakeRuntimeReset()` and overrides only the callbacks it needs through `g_usb_fake.Hooks.<ApiName>` (leaving unset hooks to use the default fake runtime implementation).
- **Bluetooth KMDF (`tests/wdf_shims/`)**:
  - Provides KMDF/NT headers (`ntddk.h`, `wdf.h`, `hidport.h`, etc.) plus `wdf_fake_runtime.h` and `wdf_fake_runtime.c`.
  - `AmtPtpHidFilter/Device.c`, `Input.c`, `Hid.c`, `ControlDevice.c`, and `Battery.c` are compiled as separate translation units against the real `AmtPtpHidFilter/include/*.h` headers and linked with `wdf_fake_runtime.o` (which provides single definitions of all WDF/NT stubs and weak defaults for cross-TU driver helpers).
  - Every Bluetooth test (`hid_read_pool_test`, `haptic_reload_test`, `bt_parity_test`, `timer_teardown_test`, `hid_feature_test`, `input_concurrency_test`) resets runtime state via `WdfFakeRuntimeReset()` and installs test-specific overrides via `g_wdf_fake.Hooks.<ApiName>`.

### Adding a New Host C Test
1. Include `<usb_fake_runtime.h>` (USB) or `<wdf_fake_runtime.h>` (Bluetooth) and compile the target driver `.c` translation unit(s) separately in `tests/Makefile`.
2. Link against `usb_fake_runtime.o` or `wdf_fake_runtime.o`; do not include driver `.c` source files directly or redefine `DEVICE_CONTEXT`, `PTP_SETTINGS`, or non-static WDF/Win32 stub symbols in test files.
3. Call `UsbFakeRuntimeReset()` or `WdfFakeRuntimeReset()` at the start of each test case and attach only test-specific `static` hook callbacks to `g_usb_fake.Hooks` / `g_wdf_fake.Hooks`.

## Running

### Linux / macOS / MSYS2 (GCC or Clang)
`make -C tests test`, `make -C tests test-asan`, and `make -C tests tsan` build and run all 12 host C suites (`mt2_protocol_test`, `hid_read_pool_test`, `haptic_reload_test`, `bt_parity_test`, `timer_teardown_test`, `hid_feature_test`, `usb_input_interrupt_test`, `usb_power_recovery_test`, `input_concurrency_test`, `usb_input_concurrency_test`, `test_three_finger_drag`, and `test_control_panel_pipe`):

```bash
make -C tests test
make -C tests test-asan
make -C tests tsan
make -C tests clean && make -C tests CC=clang test
make -C tests CC=clang test-asan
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

## Control Panel Named-Pipe Tests

### Host-Side Mock C Unit Tests (`tests/test_control_panel_pipe.c`)
Exercises `AmtPtpDeviceUsbUm/ControlPanel.c` against deterministic Win32/WDF mocks (elevated reload/battery, anonymous/unprivileged `ACTUATE`, denied privileged commands, fail-closed `RevertToSelf()` failure, stalled client timeouts + recovery, and orderly stop). Included in `make -C tests test` and `make -C tests test-asan`, or run individually:

```bash
make -C tests test_control_panel_pipe && ./tests/test_control_panel_pipe
```

### Windows User-Mode Pipe Contract Tests (`tests/windows_pipe_test/`)
Compiles the real `AmtPtpDeviceUsbUm/ControlPanel.c` against real Windows `kernel32.lib` and `advapi32.lib` (no Win32 mocks) and exercises the actual shared `TokenImpersonationLevel.Identification` client (`AmtPtpControlPanel.Shared.UsbPipeClient`, used by both WinUI 3 and WinForms), an `Anonymous` client (`haptic_test.py` contract), and stalled client recovery against real Windows named-pipe impersonation and `CheckTokenMembership`. No driver install or privilege change is required (the test adapts to whether the current process is elevated or standard-user).

Run from an x64 Native Tools Command Prompt for VS 2022 at the repository root:
```cmd
dotnet build tests\windows_pipe_test\WindowsPipeContractTests.csproj -c Release
cl /nologo /LD /W4 /WX /Itests\windows_pipe_test\wdf_shim tests\windows_pipe_test\control_panel_pipe_server.c /Fo:tests\windows_pipe_test\control_panel_pipe_server.obj /Fe:tests\windows_pipe_test\bin\Release\net8.0-windows\control_panel_pipe_server.dll /link kernel32.lib advapi32.lib
dotnet run --project tests\windows_pipe_test\WindowsPipeContractTests.csproj -c Release --no-build
```
