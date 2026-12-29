<p align="center">
  <img src="Assets/logo.png" width="64" alt="FanPilot logo">
</p>

<h1 align="center">FanPilot</h1>

<p align="center">Your own fan curve or fixed fan speed for ASUS laptops, even ones where Armoury Crate offers no manual fan control.</p>

<p align="center">
  <a href="../../releases/latest"><b>Download the installer</b></a>
</p>

![Fan curve](docs/curve.png)

## Why

Many ASUS laptops (for example the 2021 TUF Gaming F15) only offer the Silent, Performance and Turbo presets. Armoury Crate and other fan tools can't set fan speeds on them, because the firmware doesn't expose custom fan curves.

These laptops do support the **Fan Diagnosis** test in MyASUS, which can run the fans at a set speed. FanPilot uses that same ASUS interface to give you real control.

## Features

* **Fan curve:** drag points on a temperature to speed graph. Both fans follow the hotter of the CPU and GPU. Quiet, Balanced and Cool presets are included.
* **Fixed speed:** one speed for both fans, set with a slider or the minus and plus buttons.
* **Changes apply instantly,** with no Apply button.
* **Live readings:** CPU and GPU temperature, CPU power and each fan's RPM, with a 90 second history.
* **Safe by default:**
  * fan control starts **off** each time FanPilot opens
  * closing FanPilot hands the fans back to the laptop's own control, within seconds even if it crashes
  * the fans are never driven below 20%
  * if the temperature sensors stop responding, the fans go back to ASUS control
* Tray icon showing the CPU temperature, and an option to start with Windows.
* **Updates:** FanPilot checks for a new version when it opens and once a day, and installs it with one click.
* Adapts to laptops with one, two or three fans, and to laptops without a dedicated GPU.

![Fixed speed](docs/fixed.png)

## Settings

The settings panel lets you keep FanPilot running in the tray when you close the window, start it with Windows, check for updates, see the state of the background service, and repair or uninstall it.

<p align="center"><img src="docs/settings.png" width="420" alt="Settings panel"></p>

## Safety and privacy

* **No drivers.** FanPilot doesn't install any driver. It uses the fan library MyASUS already put on your laptop, and only after checking it's signed by ASUSTeK.
* **The fans always fall back to ASUS.** If you close FanPilot, it crashes, or the temperature sensors stop responding, the laptop takes the fans back. Even if the background service itself crashes, it hands the fans back when Windows restarts it.
* **Never below 20%.** FanPilot never runs the fans slower than that, and your laptop's own overheating protection stays active whatever the fan speed.
* **No telemetry.** FanPilot doesn't collect or send anything about you or your laptop. Its only internet request is the update check, which asks GitHub for the latest release.
* **Runs with your rights.** The window runs as you, without admin rights. Only the small background service runs as SYSTEM, and only the person signed in at the laptop can talk to it.
* **Nothing hidden.** All the code is in this repository, under the MIT license.
* **Clean uninstall.** Uninstalling hands the fans back, removes the service, and deletes FanPilot's files, settings, log and its Start with Windows entry.

## Requirements

* An **ASUS laptop** where the **Fan Diagnosis** test in MyASUS works (TUF, ROG, VivoBook, ZenBook and others)
* **MyASUS** installed, with its **ASUS System Analysis** service running
* Windows 10 (version 1809 or later) or Windows 11, 64 bit
* Administrator rights for the one time install

FanPilot doesn't work on laptops from other brands. It checks and tells you.

## Linux

A native Linux port (`fanpilotd` systemd daemon + unprivileged Qt6 GUI/tray + CLI + one-command installer) lives in [`linux/`](linux/README.md). It talks directly to the ASUS HealthyTable EC ports (`0x25C`/`0x25D`) with no Windows drivers or proprietary DLLs required.

## Install

1. Download **FanPilot Setup** from the [latest release](../../releases/latest) and run it.
2. Windows SmartScreen may say *"Windows protected your PC"* because the installer isn't code signed yet. Click **More info**, then **Run anyway**.
3. Follow the wizard, then open **FanPilot** from the Start menu.
4. Turn **Fan control** on and choose **Fan curve** or **Fixed speed**.

To uninstall, go to **Settings**, **Apps**, **FanPilot**. Uninstalling hands the fans back to the laptop.

<p align="center"><img src="docs/setup.png" width="560" alt="FanPilot Setup"></p>

## How it works

ASUS's fan interface only accepts commands from the SYSTEM account, so FanPilot has two parts:

* **FanPilot service** runs as SYSTEM and is the only part that touches the fans. It loads `AsusWinIO64.dll` from the laptop's own MyASUS installation (after checking it's signed by ASUSTeK), reads temperatures and fan speeds, and sets the fan speed through the Fan Diagnosis test mode.
* **FanPilot window** runs as you and provides the interface. It talks to the service over a local named pipe that only the signed in user can reach.

The service only controls the fans while the window is open and fan control is switched on. Otherwise the laptop's firmware runs them as usual.

To check for updates, the window asks GitHub for FanPilot's latest release. The request sends nothing about you or your laptop. An update is downloaded from this repository's releases and checked against GitHub's SHA256 checksum before it runs.

FanPilot does **not** include any ASUS files.

## Build from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) and [Inno Setup 6.7 or later](https://jrsoftware.org/isinfo.php).

```powershell
.\Installer\build.ps1
```

This builds the app and packs it into `Release\FanPilot Setup <version>.exe`, the only file it leaves behind.

```
Core/        settings model and shared types
Native/      ASUS library loader and signature check
Service/     SYSTEM service: control loop, pipe server, service registration
UI/          WPF window, curve editor, tray icon
Installer/   Inno Setup script, wizard artwork, build script
```

## Disclaimer

FanPilot is an independent project and is **not affiliated with or endorsed by ASUSTeK Computer Inc.** ASUS, TUF, ROG, MyASUS and Armoury Crate are trademarks of their owners.

FanPilot drives your laptop's fans through an ASUS diagnostic interface. It has been tested on a TUF Gaming F15 (FX506HC), and other models may behave differently. Use it at your own risk and keep an eye on temperatures: a fixed low fan speed won't speed up when the laptop gets hot.

## Author

FanPilot is made by Varun Sharma.

## License

[MIT](LICENSE)
