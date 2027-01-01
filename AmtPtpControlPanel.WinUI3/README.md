# Magic Trackpad 2 Control Panel (WinUI 3)

A modern WinUI 3 re-implementation of the WinForms `AmtPtpControlPanel`.
It keeps the exact same driver/registry behavior but replaces the UI with a
clean, theme-aware Windows 11 style layout (Mica backdrop, cards, modern
controls).

## Build requirements

- Windows 10 1809+ or Windows 11
- Visual Studio 2022 with the **.NET desktop development** workload
- **Windows App SDK** (the project uses the `Microsoft.WindowsAppSDK`
  NuGet package, so it is restored automatically)
- .NET 8 SDK

## Build & run

1. Open `AmtPtpControlPanel.WinUI3.csproj` in Visual Studio 2022.
2. Select the **x64** or **ARM64** configuration matching your target device.
3. Build and run.

The app is configured as an **unpackaged, self-contained Windows App SDK**
application and uses an `asInvoker` manifest so standard users can launch it
without a UAC prompt for Live View, settings inspection, Windows Touchpad
Settings, and `HKCU` preferences. Clicking **Apply** while unelevated requests
on-demand UAC elevation (`runas`) via a short-lived internal CLI helper to
write `HKLM` driver settings and reload both drivers.

> If your machine already has the matching Windows App SDK runtime installed and
> you prefer framework-dependent deployment, set
> `<WindowsAppSDKSelfContained>false</WindowsAppSDKSelfContained>` in the
> `.csproj`.

## Publish (self-contained single exe)

The publish profiles are configured for a **single-file** build. The result is
a single `AmtPtpControlPanel.WinUI3.exe`. The translations XML is embedded in
the executable, and the UI language and the live view options are persisted in
`HKCU\Software\AmtPtpControlPanel`.

The exe is self-contained, so it runs on a clean Windows 10/11 machine with no
.NET or Windows App SDK install. On first launch it extracts the bundled
WinUI/native libraries to a temp folder, so startup is slightly slower.

> Note: WinUI 3 single-file publishing is a community technique and is not
> officially supported by Microsoft.

### Visual Studio

1. Right-click the project → **Publish**.
2. Choose the **win-x64** or **win-arm64** folder profile
   (`Properties\PublishProfiles\win-x64.pubxml` or `win-arm64.pubxml`).
3. Click **Publish**.

Output folders: `bin\publish\win-x64\` and `bin\publish\win-arm64\`.

### Command line

```powershell
# x64 (uses Properties\PublishProfiles\win-x64.pubxml)
dotnet publish AmtPtpControlPanel.WinUI3.csproj -p:PublishProfile=win-x64

# ARM64
dotnet publish AmtPtpControlPanel.WinUI3.csproj -p:PublishProfile=win-arm64
```

## Project layout

| File | Purpose |
| --- | --- |
| `App.xaml` / `App.xaml.cs` | WinUI 3 application entry point |
| `MainWindow.xaml` / `MainWindow.xaml.cs` | Main settings window and UI logic |
| `ApplyOutcome.cs` | Evaluates registry save and driver reload results into user-facing feedback and retry actions |
| `DeviceChangeWatcher.cs` | Subclasses the window to listen for `WM_DEVICECHANGE` arrival/removal notifications for USB and Bluetooth devices |
| `DeviceStatusLogic.cs` | Tracks device connection state snapshots, battery source, and status transitions |
| `DiagnosticsService.cs` | Collects OS, PnP device, registry settings, event log, and SetupAPI excerpts into a diagnostics bundle |
| `ElevationHelper.cs` | Detects admin status and runs on-demand elevated Apply via CLI payload |
| `HapticPreviewController.cs` | Serializes and coalesces haptic feedback preview actuations with cancellation support |
| `LiveViewLifecycle.cs` | Coordinates starting and stopping the live view across window activation and tab changes |
| `LiveViewSettings.cs` | Persists Live View display preferences (`DarkPad`, `ShowHover`, `ShowDetails`) in `HKCU\Software\AmtPtpControlPanel` |
| `LocalizationManager.cs` | Loads embedded translations and persists the UI language in the registry |
| `PnpDeviceService.cs` | Queries and manages Magic Trackpad 2 PnP device state, driver metadata, and device restarts |
| `SettingsService.cs` | Reads/writes the UMDF + HID filter registry parameters |
| `SettingsUiLogic.cs` | Pure UI formatting, clamping, and validation helpers for Control Panel settings cards |
| `TouchpadReader.cs` | Reads raw Precision Touchpad HID input reports and decodes finger contacts and ellipses |
| `TrackpadDeviceProbe.cs` | Probes USB/Bluetooth trackpad connection state, battery level, and triggers driver reloads via shared IPC |
| `TrackpadLiveView.cs` | Renders the interactive live trackpad surface, contact ellipses, palm indicators, and click feedback |
| `UpdateService.cs` | Checks GitHub Releases for updates on the build's `UpdateChannel`, parses SemVer tags, and persists update preferences |
| `WindowMinSizeSubclass.cs` | Subclasses the window for DPI-aware sizing, clamping, and minimum window dimensions |
| `../AmtPtpControlPanel.Shared/DeviceIpcClient.cs` | Shared async named-pipe (USB) and `DeviceIoControl` (Bluetooth) IPC client |
| `app.manifest` | `asInvoker` execution level and DPI settings |

## Notes

- The legacy WinForms project in `../AmtPtpControlPanel` also uses an
  `asInvoker` manifest and on-demand UAC elevation on Apply (see `Program.cs`,
  `app.manifest`, and `Main.cs`).
- Translations are embedded; to change them, edit
  `AmtPtpControlPanel.Localization.xml` and rebuild.
