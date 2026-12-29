# FanPilot for Linux (CLI Prototype)

A zero-dependency Python 3 port of FanPilot's core fan control engine for Linux — **no `AsusWinIO64.dll` or Windows drivers required**.

## How it works

On Windows, FanPilot calls ASUS's `HealthyTable_*` exports in `AsusWinIO64.dll`. Those functions send a compact command protocol to the Embedded Controller over private I/O ports `0x25C` (data) and `0x25D` (command/status), independent of the standard ACPI EC (`0x62`/`0x66`):

| Command | Payload | Meaning |
|---|---|---|
| `0xBB` | `0x50` | HealthyTable version (read) |
| `0xDD` | `0x02 0x30 0x00` | Fan count (read) |
| `0xDD` | `0x02/0x82 0x31 <0\|1>` | Fan control mode (global: `0` = EC auto, `1` = manual) |
| `0xDD` | `0x82 0x32 <idx>` | Select fan index (`0` = CPU, `1` = GPU) |
| `0xDD` | `0x02 0x33 0x00` / `0x02 0x34 0x00` | Fan RPM low/high byte (`(hi << 8) \| lo`) |
| `0xDD` | `0x02/0x82 0x35 <0..255>` | Fan PWM duty |

This prototype speaks that exact protocol through `/dev/port` and works even on laptops where `asus_custom_fan_curve` / WMI fan curves are stubbed out in the DSDT (confirmed on **ASUS TUF Gaming F17 `FX706HCB`, BIOS `316`**).

## Safety

- Validates `HealthyTable` version and fan count **before** any write.
- Never sets fan speed below **20%**.
- Restores automatic EC control (`0x31 = 0`) on exit, `Ctrl+C`, `SIGTERM`, or repeated sensor read failure.

## Usage

```bash
# Read-only compatibility check (no writes to fan mode or duty)
sudo python3 linux/fanpilot.py status

# Pin both fans at 100% (Ctrl+C returns control to the EC)
sudo python3 linux/fanpilot.py fixed 100

# Run a custom temperature-to-speed curve
sudo python3 linux/fanpilot.py curve --points "40:25,55:45,65:65,75:85,82:100"

# Immediately hand fans back to the EC firmware curve
sudo python3 linux/fanpilot.py auto
```

## Confirmed Hardware

- **ASUS TUF Gaming F17 (`FX706HCB`, BIOS `FX706HCB.316`, CachyOS Linux `7.4.0-6-cachyos-bore`)** — HealthyTable v5, 2 fans; verified 2890 RPM (40% auto) → 5689 / 5734 RPM (100% manual) and clean restore to auto mode.
