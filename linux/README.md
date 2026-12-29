# FanPilot for Linux

Custom fan curves and fixed fan speed control for ASUS laptops on Linux — **no `AsusWinIO64.dll` or Windows drivers required**.

Includes:

- **`fanpilotd`** — root systemd daemon speaking the ASUS HealthyTable EC protocol over `/dev/port` (`0x25C`/`0x25D`) and exposing a Unix domain socket (`/run/fanpilot/fanpilot.sock`).
- **`fanpilot-gui`** — sleek dark Qt6 (`PySide6` or `PyQt6`) GUI + live CPU temperature system tray icon (**runs unprivileged as your user**).
- **`fanpilot`** — standalone zero-dependency CLI (`status`, `auto`, `fixed`, `curve`).
- **`install.sh` / `uninstall.sh`** — one-command setup and clean removal.

## Quick Install

```bash
cd linux
sudo ./install.sh
```

The installer:

1. Installs `PyQt6` automatically if missing (`pacman` / `apt` / `dnf`).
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

## Safety

- Validates `HealthyTable` version and fan count **before** any write.
- Fan control starts **OFF** every time `fanpilotd` or `fanpilot-gui` starts.
- Never sets fan speed below **20%**.
- **Heartbeat lease:** if the GUI closes, crashes, or hangs for >6 seconds, `fanpilotd` automatically hands fan control back to the EC firmware curve.
- Restores automatic EC control on repeated sensor failures, `SIGINT`, `SIGTERM`, and daemon shutdown.

## Confirmed Hardware

- **ASUS TUF Gaming F17 (`FX706HCB`, BIOS `FX706HCB.316`, CachyOS Linux `7.4.0-6-cachyos-bore`)** — HealthyTable v5, 2 fans; verified 2890 RPM (40% auto) → 5689 / 5734 RPM (100% manual) and clean restore to auto mode.
