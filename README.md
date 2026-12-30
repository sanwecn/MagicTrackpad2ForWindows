# Magic Trackpad 2 Precision Touchpad driver for Windows 11, signed by Microsoft, no more hacks required 🎉

This is a fork of the excellent [imbushuo](https://github.com/imbushuo/mac-precision-touchpad) driver for the Magic Trackpad 2. **It supports Bluetooth**. Compared to imbushuo or to the official 2021 Apple driver, this project adds:

- support for USB-C Magic Trackpad 2
- battery level reading
- haptic feedback control
- various options for controlling pointer precision
- a control panel:

![Control Panel](https://raw.githubusercontent.com/vitoplantamura/MagicTrackpad2ForWindows/master/assets/ControlPanel.png)

The previous version of this project used a hack to install itself in the DriverStore and couldn't support Bluetooth. At the beginning of this year, I decided to purchase an EV certificate to properly sign the driver: I paid 485 euros for it, including taxes that I have no way of recovering as an individual (btw, only organizations can request an EV certificate). I was tired of seeing people resorting to the wildest hacks to get the MT2 to work via Bluetooth 😀 (you can get a glimpse of this in the issues of this repo). **Windows drivers signing requirements and costs are unfair to open-source developers**.

## Installation on Windows 11

1) Download and run the unified installer (`MagicTrackpad2ForWindows-Setup.exe`) from the [Releases](https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases) of this repo.

The installer automatically:
- Detects your Windows version and CPU architecture (AMD64 or ARM64).
- Checks for conflicting software (**Magic Utilities** and **Trackpad++**) and prompts you to uninstall them first.
- Removes older `AmtPtpDevice`, imbushuo, or Apple trackpad driver entries from the Windows DriverStore before installing the new driver.
- Installs the signed driver and the WinUI 3 Control Panel into `Program Files\MagicTrackpad2ForWindows` and creates a **Start Menu** shortcut.
- Preserves and syncs your custom trackpad settings across driver upgrades automatically so USB and Bluetooth stay in sync without reopening the app.

2) Open **Magic Trackpad 2 Control Panel** from the Windows **Start Menu** (you can also pin it to Start or the Taskbar) to customize haptic feedback, palm rejection, and pointer precision.

### Uninstalling

Open **Windows Settings → Apps → Installed apps**, select **Magic Trackpad 2 for Windows**, and click **Uninstall**. This removes the WinUI 3 Control Panel files and Start Menu shortcut, and gives you the option to also remove the driver package from the Windows DriverStore.

### Note about Windows 10

Windows 10 AMD64 is supported through the self-signed Windows 10 installer (`MagicTrackpad2ForWindows-Win10-AMD64-Setup.exe`). During setup on Windows 10 AMD64, the installer explains the self-signed driver requirement and asks for your explicit approval before adding `MagicTrackpad2ForWindows.cer` to `LocalMachine\TrustedPublisher` and `LocalMachine\Root`.

Windows 10 ARM64 is not supported; the installer detects this at startup and exits without making any changes to your system.

## Credits

- [This excellent PR](https://github.com/imbushuo/mac-precision-touchpad/pull/533) of [1Revenger1](https://github.com/1Revenger1) to the imbushuo repo, which fixes the "near field fingers" problem, cleans up the code, and removes the QueryPerformanceCounter call in the interrupt function.
- The haptic feedback control messages sent by the driver to the MT2 in this project are based on the excellent reverse engineering work of [dos1](https://github.com/dos1) ([here](https://github.com/mwyborski/Linux-Magic-Trackpad-2-Driver/issues/28#issuecomment-451625504)).
- My long-time friends at [Landlogic IT](https://landlogic.it/), who took care of the grueling process of gaining access to Microsoft's Hardware Dashboard and who take care of signing the driver packages for me.
- @ordens, Taylor Sharp, @Wikiwix, @nagromc, @danspel, 乔​泽昱, Purasu Oy, Patrick Adler, @macleodal for their contribution to the purchase of the EV certificate ([more info here](https://github.com/vitoplantamura/MagicTrackpad2ForWindows/issues/31)).
