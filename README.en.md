# Razer Barracuda X Battery Tray

[Русская версия](README.md)

A lightweight, standalone Windows system tray battery indicator for the **Razer Barracuda X (2022)** wireless headset over its **2.4 GHz USB-C dongle** (`1532:0552` Macronix and `1532:0550` YS-Tech).

Razer Synapse does not show the battery level of the Barracuda X over 2.4 GHz, and Windows only reports battery status over Bluetooth. This utility queries the headset's battery voltage directly through the 2.4 GHz receiver using read-only HID commands—no Razer software, Python, or extra runtimes required.

---

## Features

- **Apple-inspired tray icon styles** (switchable from the tray menu):
  - **Apple iOS** *(default)*: Battery pill with percentage inside and color-coded states (`80–100%` green, `50–79%` white, `21–49%` yellow, `0–20%` gray + red level fill, plus lightning bolt while charging).
  - **Apple macOS**: Classic outlined battery bar with colored fill and charging bolt.
- **Smart low-battery alerts (`20%`, `10%`, `5%`)**:
  - Displays a sleek dark Windows 11 toast popup above the system tray (works even when Windows **Do Not Disturb** blocks standard balloon tips), without stealing focus from fullscreen games.
- **Smart charging & sleep handling**:
  - Detects active charging and keeps showing the last pre-charge percentage instead of jumping to `100%` from elevated charger voltage.
  - Shows a muted sleep/cache indicator for 2 minutes on brief disconnects, then switches to `--` and polls every 10 seconds to pick the headset back up immediately when turned on.
- **Windows sleep/resume aware**: Automatically refreshes when the PC wakes from sleep.
- **Zero bloat**: Single ~38 KB `.exe` built with Windows' built-in C# compiler (`csc.exe`), optional **Start with Windows**, and auto-rotating log file (`tray.log`).

---

## Supported Hardware

| USB VID:PID | Bridge Chip | Status |
|---|---|---|
| `1532:0552` | Macronix | Tested & calibrated |
| `1532:0550` | YS-Tech | Supported |

---

## Quick Start

1. Download `BarracudaBatteryTray.exe` from the [Releases](../../releases) page.
2. Plug in your 2.4 GHz USB dongle and turn on your headset.
3. Run `BarracudaBatteryTray.exe`.
4. *(Windows 11)* If the icon appears under the `^` overflow menu, drag it onto the taskbar to keep it always visible.
5. Right-click the tray icon to switch icon style, refresh manually, or enable **Start with Windows**.

### CLI Check

You can query the battery once from PowerShell/CMD:

```powershell
.\BarracudaBatteryTray.exe --once
```

---

## Build from Source

No Visual Studio or .NET SDK installation is required—Windows already includes the C# compiler (`csc.exe` from .NET Framework 4.x):

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

To create a release ZIP package in `dist\`:

```powershell
powershell -ExecutionPolicy Bypass -File .\release.ps1
```

---

## Credits & License

- Released under the [MIT License](LICENSE).
- HID bridge protocol (`1532:0550` / `1532:0552`) is based on [mehdibouchami/razer-barracuda-x-battery](https://github.com/mehdibouchami/razer-barracuda-x-battery) and [KhromotozzDevOut/razer-barracuda-battery-tray](https://github.com/KhromotozzDevOut/razer-barracuda-battery-tray) (MIT).
- Not affiliated with or endorsed by Razer Inc. "Razer" and "Barracuda" are trademarks of Razer Inc.
