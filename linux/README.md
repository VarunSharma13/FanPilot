# FanPilot for Linux

> **Experimental:** This Linux port is newly built, has only been tested on a single laptop model (**ASUS TUF Gaming F17 `FX706HCB`**), and may contain bugs. Please keep an eye on your temperatures and fan RPMs, and report any issues you encounter.

Custom fan curves and fixed fan speed control for ASUS laptops on Linux — **no `AsusWinIO64.dll` or Windows drivers required**.

Includes:

- **`fanpilotd`** — root systemd daemon speaking the ASUS HealthyTable EC protocol over `/dev/port` (`0x25C`/`0x25D`) and exposing a Unix domain socket (`/run/fanpilot/fanpilot.sock`).
- **`fanpilot-gui`** — dark Qt6 (`PySide6` or `PyQt6`) GUI with live CPU/GPU/fan sparklines, glowing active toggles, dynamic system tray icon, and autostart toggle (**runs unprivileged as your user**).
- **`fanpilot`** — standalone zero-dependency CLI (`status`, `auto`, `fixed`, `curve`).
- **`install.sh` / `uninstall.sh`** — one-command setup and clean removal.

## Quick Install

```bash
cd linux
sudo ./install.sh
```

The installer:

1. Checks for `PySide6` or `PyQt6` and installs one automatically if missing (`pacman` / `apt` / `dnf`).
2. Runs a **read-only EC compatibility check** before touching systemd — aborts safely if your laptop isn't compatible.
3. Installs `/opt/fanpilot`, `fanpilotd.service`, `/usr/local/bin/fanpilot`, `/usr/local/bin/fanpilot-gui`, and the app menu launcher.
4. Starts `fanpilotd` (with fan control **OFF** by default).

Launch from your app menu (**FanPilot**) or run:

```bash
fanpilot-gui
```

## Uninstall

```bash
sudo ./uninstall.sh
```

Stopping `fanpilotd` immediately hands fans back to the ASUS firmware curve.

## CLI Usage

```bash
# Read-only compatibility check (no writes to fan mode or duty)
sudo fanpilot status

# Pin both fans at 100% (Ctrl+C returns control to the EC)
sudo fanpilot fixed 100

# Run a custom temperature-to-speed curve
sudo fanpilot curve --points "40:25,55:45,65:65,75:85,82:100"

# Immediately hand fans back to the EC firmware curve
sudo fanpilot auto
```

## How It Works

On Windows, FanPilot calls ASUS's `HealthyTable_*` exports in `AsusWinIO64.dll`. Those functions send a compact command protocol to the Embedded Controller over private I/O ports `0x25C` (data) and `0x25D` (command/status), independent of the standard ACPI EC (`0x62`/`0x66`):

| Command  | Payload                                 | Meaning                                                    |
| -------- | --------------------------------------- | ---------------------------------------------------------- |
| `0xBB` | `0x50`                                | HealthyTable version (read)                                |
| `0xDD` | `0x02 0x30 0x00`                      | Fan count (read)                                           |
| `0xDD` | `0x02/0x82 0x31 <0\|1>`                | Fan control mode (global: `0` = EC auto, `1` = manual) |
| `0xDD` | `0x82 0x32 <idx>`                     | Select fan index (`0` = CPU, `1` = GPU)                |
| `0xDD` | `0x02 0x33 0x00` / `0x02 0x34 0x00` | Fan RPM low/high byte (`(hi << 8) \| lo`)                 |
| `0xDD` | `0x02/0x82 0x35 <0..255>`             | Fan PWM duty                                               |

## Features

- **Fan curve & presets:** interactive draggable curve editor with `Quiet`, `Balanced`, `Cool` presets (plus `0 dB` when Fan Stop is enabled).
- **Fixed speed:** slider with `-`/`+` buttons and quick-set pills (`20%`, `40%`, `60%`, `80%`, `100% Max`, plus `0% Stop` when Fan Stop is enabled).
- **Independent per-fan control:** uncheck **Link fans** to give each fan its own curve, fixed speed, and temperature sensor (`CPU`, `GPU`, or `Max (CPU/GPU)`). UI adapts dynamically to 1, 2, or 3+ fan laptops.
- **Optional Fan Stop (0%):** disabled by default. Enabling **Enable Fan Stop (0%)** unlocks `0%` on the slider/curve, the `0 dB` preset, and tray actions. A **65°C safety cutoff** (with 5°C hysteresis) automatically restores EC auto control if temps climb; it can be manually disabled with an on-screen warning.
- **System tray & autostart:** live CPU temperature tray icon, quick preset/max/stop actions, **Keep in tray**, and **Start at login** (`~/.config/autostart/fanpilot.desktop`).

## Safety

- Validates `HealthyTable` version and fan count **before** any write.
- Fan control starts **OFF** every time `fanpilotd` or `fanpilot-gui` starts.
- Never sets fan speed below **20%** unless **Enable Fan Stop (0%)** is explicitly turned on (with the **65°C safety cutoff** enabled by default).
- **Heartbeat lease:** if the GUI closes, crashes, or hangs for >6 seconds, `fanpilotd` automatically hands fan control back to the EC firmware curve.
- Restores automatic EC control on repeated sensor failures, `SIGINT`, `SIGTERM`, and daemon shutdown.

## Confirmed Hardware

- **ASUS TUF Gaming F17 (`FX706HCB`, BIOS `FX706HCB.316`, CachyOS Linux `7.4.0-6-cachyos-bore`)** — HealthyTable v5, 2 fans; verified ~2890 RPM (40% auto) → ~5900 RPM (100% manual), `0 RPM` Fan Stop, independent per-fan control, and clean restore to auto mode.
