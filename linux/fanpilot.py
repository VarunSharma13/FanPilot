#!/usr/bin/env python3
"""
FanPilot for Linux - direct EC fan control for ASUS laptops (no AsusWinIO64.dll needed).

Uses the exact same HealthyTable command protocol that AsusWinIO64.dll sends on Windows,
over the private EC command/data I/O ports 0x25D (cmd/status) and 0x25C (data):
  BB 50         -> HealthyTable version (read)
  DD 02 30 00   -> Fan count (read)
  DD 02/82 31 X -> Fan test/manual mode (global: 0 = EC auto, 1 = manual)
  DD 82 32 IDX  -> Select fan index (0 = CPU, 1 = GPU, ...)
  DD 02 33 00   -> Fan RPM low byte (read)
  DD 02 34 00   -> Fan RPM high byte (read)
  DD 02/82 35 D -> Fan PWM duty 0..255 (read/write)

Safety defaults (matching FanPilot on Windows):
  - Validates HealthyTable version & fan count before any write.
  - Never drives fans below MIN_PERCENT (20%).
  - Always restores EC auto mode (reg 0x31 = 0) on exit, SIGINT, SIGTERM, or sensor loss.
  - Zero external dependencies (Python 3 stdlib only).
"""

import argparse
import glob
import os
import signal
import subprocess
import sys
import time
from typing import List, Optional, Tuple

DATA_PORT = 0x25C
CMD_PORT = 0x25D
OBF = 0x01
IBF = 0x02

MIN_PERCENT = 20
DEFAULT_CURVE = "40:25,55:45,65:65,75:85,82:100"


class AsusEC:
    """Direct reader/writer for the ASUS HealthyTable EC command channel (0x25C/0x25D)."""

    def __init__(self, data_port: int = DATA_PORT, cmd_port: int = CMD_PORT):
        self.data_port = data_port
        self.cmd_port = cmd_port
        self._file = None
        self._fd: Optional[int] = None
        self.fan_count = 0
        self.table_version = 0

    def open(self) -> None:
        self._file = open("/dev/port", "r+b", buffering=0)
        self._fd = self._file.fileno()
        st = self._inb(self.cmd_port)
        if st == 0xFF:
            self.close()
            raise RuntimeError(f"EC status port 0x{self.cmd_port:03X} returned 0xFF (unsupported hardware)")
        ver = self._tx(0xBB, (0x50,), expect_reply=True)
        cnt = self._tx(0xDD, (0x02, 0x30, 0x00), expect_reply=True)
        if ver is None or cnt is None or cnt < 1 or cnt > 4:
            self.close()
            raise RuntimeError(f"HealthyTable validation failed: version={ver}, fan_count={cnt}")
        self.table_version = ver
        self.fan_count = cnt

    def close(self) -> None:
        if self._file is not None:
            try:
                self._file.close()
            except Exception:
                pass
        self._file = None
        self._fd = None

    def _inb(self, port: int) -> int:
        assert self._fd is not None
        os.lseek(self._fd, port, os.SEEK_SET)
        return os.read(self._fd, 1)[0]

    def _outb(self, port: int, val: int) -> None:
        assert self._fd is not None
        os.lseek(self._fd, port, os.SEEK_SET)
        os.write(self._fd, bytes([val & 0xFF]))

    def _wait_ibf_clear(self, timeout: float = 0.1) -> bool:
        t0 = time.monotonic()
        while time.monotonic() - t0 < timeout:
            st = self._inb(self.cmd_port)
            if st == 0xFF:
                return False
            if (st & IBF) == 0:
                return True
            time.sleep(0.0005)
        return False

    def _wait_obf_set(self, timeout: float = 0.1) -> bool:
        t0 = time.monotonic()
        while time.monotonic() - t0 < timeout:
            st = self._inb(self.cmd_port)
            if st == 0xFF:
                return False
            if (st & OBF) != 0:
                return True
            time.sleep(0.0005)
        return False

    def _tx(self, cmd: int, payload: Tuple[int, ...], expect_reply: bool = True) -> Optional[int]:
        for _ in range(8):
            st = self._inb(self.cmd_port)
            if st == 0xFF:
                return None
            if (st & OBF) == 0:
                break
            _ = self._inb(self.data_port)
            time.sleep(0.0005)

        if not self._wait_ibf_clear():
            return None
        self._outb(self.cmd_port, 0xFF)  # preamble

        if not self._wait_ibf_clear():
            return None
        self._outb(self.cmd_port, cmd)

        for b in payload:
            if not self._wait_ibf_clear():
                return None
            self._outb(self.data_port, b)

        if expect_reply:
            if not self._wait_obf_set():
                return None
            return self._inb(self.data_port)
        return 0

    def get_mode(self) -> Optional[int]:
        return self._tx(0xDD, (0x02, 0x31, 0x00), expect_reply=True)

    def read_fan(self, idx: int) -> Tuple[int, Optional[int]]:
        self._tx(0xDD, (0x82, 0x32, idx), expect_reply=False)
        time.sleep(0.005)
        lo = self._tx(0xDD, (0x02, 0x33, 0x00), expect_reply=True)
        hi = self._tx(0xDD, (0x02, 0x34, 0x00), expect_reply=True)
        duty = self._tx(0xDD, (0x02, 0x35, 0x00), expect_reply=True)
        rpm = ((hi << 8) | lo) if (lo is not None and hi is not None) else -1
        return rpm, duty

    def set_fans_percent(self, duties: List[int], reassert_mode: bool = True, min_percent: int = MIN_PERCENT) -> None:
        if reassert_mode:
            # Select -> manual mode -> re-select -> duty (avoids race on EC curve overwrite)
            self._tx(0xDD, (0x82, 0x32, 0), expect_reply=False)
            time.sleep(0.002)
            self._tx(0xDD, (0x82, 0x31, 1), expect_reply=False)
            time.sleep(0.002)
        # Send all fan duty writes tightly back-to-back so linked fans ramp as close together as possible
        clamped = [round(max(min_percent, min(100, int(p))) * 255 / 100) for p in duties[: self.fan_count]]
        for idx, duty in enumerate(clamped):
            self._tx(0xDD, (0x82, 0x32, idx), expect_reply=False)
            time.sleep(0.001)
            self._tx(0xDD, (0x82, 0x35, duty), expect_reply=False)
        time.sleep(0.005)

    def set_all_percent(self, percent: int, reassert_mode: bool = True, min_percent: int = MIN_PERCENT) -> None:
        self.set_fans_percent([percent] * self.fan_count, reassert_mode=reassert_mode, min_percent=min_percent)

    def release(self) -> None:
        # Mode register alone hands all fans back to the EC firmware curve
        self._tx(0xDD, (0x82, 0x31, 0), expect_reply=False)
        time.sleep(0.01)


def read_cpu_temp() -> Optional[float]:
    for name_path in glob.glob("/sys/class/hwmon/hwmon*/name"):
        try:
            name = open(name_path).read().strip()
        except OSError:
            continue
        if name in ("coretemp", "k10temp", "zenpower"):
            temp_path = os.path.join(os.path.dirname(name_path), "temp1_input")
            try:
                val = int(open(temp_path).read().strip()) / 1000.0
                if 0 < val < 125:
                    return val
            except (OSError, ValueError):
                pass
    return None


def read_gpu_temp() -> Optional[float]:
    try:
        out = subprocess.check_output(
            ["nvidia-smi", "--query-gpu=temperature.gpu", "--format=csv,noheader,nounits"],
            stderr=subprocess.DEVNULL,
            timeout=1.0,
            text=True,
        ).strip()
        if out:
            val = float(out.splitlines()[0].strip())
            if 0 < val < 125:
                return val
    except Exception:
        pass
    return None


def parse_curve(spec: str) -> List[Tuple[float, int]]:
    pts = []
    for part in spec.split(","):
        part = part.strip()
        if not part:
            continue
        t_s, p_s = part.split(":", 1)
        t = float(t_s.strip())
        p = max(MIN_PERCENT, min(100, int(round(float(p_s.strip())))))
        pts.append((t, p))
    pts.sort(key=lambda x: x[0])
    if len(pts) < 2:
        raise ValueError("Curve must have at least 2 points, e.g. '40:25,65:65,82:100'")
    return pts


def interpolate_curve(points: List[Tuple[float, int]], temp: float) -> int:
    if temp <= points[0][0]:
        return points[0][1]
    if temp >= points[-1][0]:
        return points[-1][1]
    for (t0, p0), (t1, p1) in zip(points, points[1:]):
        if t0 <= temp <= t1:
            frac = (temp - t0) / (t1 - t0) if t1 > t0 else 0.0
            return int(round(p0 + frac * (p1 - p0)))
    return points[-1][1]


def install_stop_handler(flag: dict) -> None:
    def _handle(_signum, _frame):
        flag["stop"] = True

    signal.signal(signal.SIGINT, _handle)
    signal.signal(signal.SIGTERM, _handle)


def cmd_status(ec: AsusEC) -> int:
    mode = ec.get_mode()
    cpu_t = read_cpu_temp()
    gpu_t = read_gpu_temp()
    mode_str = "auto (EC)" if mode == 0 else "manual" if mode == 1 else f"unknown ({mode})"
    print(f"HealthyTable version : {ec.table_version}")
    print(f"Fan count            : {ec.fan_count}")
    print(f"Control mode (0x31)  : {mode_str}")
    print(f"CPU temp             : {cpu_t:.1f} °C" if cpu_t is not None else "CPU temp             : n/a")
    if gpu_t is not None:
        print(f"GPU temp             : {gpu_t:.1f} °C")
    for idx in range(ec.fan_count):
        rpm, duty = ec.read_fan(idx)
        pct = f"{round(duty * 100 / 255)}%" if duty is not None else "n/a"
        print(f"Fan {idx}                : {rpm} RPM  (duty {duty}/255, ~{pct})")
    return 0


def cmd_auto(ec: AsusEC) -> int:
    ec.release()
    mode = ec.get_mode()
    print(f"Returned fans to EC automatic control (reg 0x31 = {mode}).")
    return 0


def cmd_fixed(ec: AsusEC, percent: int, interval: float) -> int:
    if percent < MIN_PERCENT or percent > 100:
        print(f"Error: percent must be between {MIN_PERCENT} and 100 (got {percent}).", file=sys.stderr)
        return 2
    stop = {"stop": False}
    install_stop_handler(stop)
    print(f"Pinning {ec.fan_count} fans at {percent}% (Ctrl+C to return control to EC)...")
    try:
        tick = 0
        while not stop["stop"]:
            # Re-assert manual mode on first tick and every 10 ticks
            ec.set_all_percent(percent, reassert_mode=(tick % 10 == 0))
            cpu_t = read_cpu_temp()
            rpms = [ec.read_fan(i)[0] for i in range(ec.fan_count)]
            rpm_str = " / ".join(f"fan{i}={r}" for i, r in enumerate(rpms))
            t_str = f"{cpu_t:.1f}°C" if cpu_t is not None else "n/a"
            print(f"\rCPU={t_str} | {rpm_str} RPM | target={percent}%   ", end="", flush=True)
            tick += 1
            time.sleep(interval)
    finally:
        print()
        ec.release()
        print("Restored EC automatic fan control.")
    return 0


def cmd_curve(ec: AsusEC, curve_spec: str, interval: float, use_gpu: bool) -> int:
    points = parse_curve(curve_spec)
    stop = {"stop": False}
    install_stop_handler(stop)
    print(f"Running curve {points} (Ctrl+C to return control to EC)...")
    misses = 0
    tick = 0
    last_pct = -1
    try:
        while not stop["stop"]:
            cpu_t = read_cpu_temp()
            gpu_t = read_gpu_temp() if use_gpu else None
            temps = [t for t in (cpu_t, gpu_t) if t is not None]
            if not temps:
                misses += 1
                if misses >= 3:
                    print("\nSensor read failed 3 times — releasing fans to EC!", file=sys.stderr)
                    break
                time.sleep(interval)
                continue
            misses = 0
            hot = max(temps)
            target = interpolate_curve(points, hot)
            if target != last_pct or tick % 10 == 0:
                ec.set_all_percent(target, reassert_mode=(tick % 10 == 0))
                last_pct = target
            rpms = [ec.read_fan(i)[0] for i in range(ec.fan_count)]
            rpm_str = " / ".join(f"fan{i}={r}" for i, r in enumerate(rpms))
            g_str = f" GPU={gpu_t:.1f}°C" if gpu_t is not None else ""
            print(f"\rCPU={cpu_t:.1f}°C{g_str} (max={hot:.1f}°C) | target={target}% | {rpm_str} RPM   ", end="", flush=True)
            tick += 1
            time.sleep(interval)
    finally:
        print()
        ec.release()
        print("Restored EC automatic fan control.")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="FanPilot for Linux (direct EC fan control for ASUS laptops)")
    sub = parser.add_subparsers(dest="cmd", required=True)

    sub.add_parser("status", help="Read-only check: table version, fans, RPM, mode, temperature")
    sub.add_parser("auto", help="Hand fan control back to the EC firmware curve")

    p_fixed = sub.add_parser("fixed", help="Pin all fans to a fixed percentage (20-100%%)")
    p_fixed.add_argument("percent", type=int, help="Target fan speed percentage (20-100)")
    p_fixed.add_argument("--interval", type=float, default=1.5, help="Refresh interval in seconds")

    p_curve = sub.add_parser("curve", help="Run a custom temperature->speed fan curve")
    p_curve.add_argument("--points", default=DEFAULT_CURVE, help=f"Curve points (default: {DEFAULT_CURVE})")
    p_curve.add_argument("--interval", type=float, default=1.5, help="Poll interval in seconds")
    p_curve.add_argument("--no-gpu", action="store_true", help="Do not poll nvidia-smi for GPU temperature")

    args = parser.parse_args()

    if os.geteuid() != 0:
        print("Error: root privileges required to access /dev/port (run with sudo).", file=sys.stderr)
        return 1

    ec = AsusEC()
    try:
        ec.open()
        if args.cmd == "status":
            return cmd_status(ec)
        if args.cmd == "auto":
            return cmd_auto(ec)
        if args.cmd == "fixed":
            return cmd_fixed(ec, args.percent, args.interval)
        if args.cmd == "curve":
            return cmd_curve(ec, args.points, args.interval, use_gpu=not args.no_gpu)
    finally:
        ec.close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
