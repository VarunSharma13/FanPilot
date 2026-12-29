#!/usr/bin/env python3
"""
fanpilotd - Root daemon for FanPilot on Linux.

Communicates directly with the ASUS Embedded Controller via fanpilot.AsusEC
and exposes a simple JSON-lines Unix domain socket so the unprivileged GUI
(or CLI) can read live telemetry and control fan curves without root rights.

Safety model (mirrors FanPilot on Windows):
  - Fan control starts OFF on daemon start.
  - Every command is sanitized (20-100% duty, 20-100°C curve points, 2-8 pts).
  - Active control uses a heartbeat lease: if no client heartbeat arrives
    within LEASE_TIMEOUT seconds (e.g. GUI closed/crashed), the daemon
    automatically hands fan control back to the EC firmware curve.
  - On repeated temperature sensor failures, fans return to EC auto mode.
  - On SIGINT / SIGTERM / shutdown, fans always return to EC auto mode.
"""

import grp
import json
import os
import pwd
import signal
import socket
import sys
import threading
import time
from typing import Dict, List, Optional, Tuple

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
if SCRIPT_DIR not in sys.path:
    sys.path.insert(0, SCRIPT_DIR)

from fanpilot import AsusEC, MIN_PERCENT, read_cpu_temp, read_gpu_temp

VERSION = "2.3.0-linux"
SOCKET_PATH = os.environ.get("FANPILOT_SOCKET", "/run/fanpilot/fanpilot.sock")
LEASE_TIMEOUT = 6.0
TICK_INTERVAL = 1.0
REASSERT_EVERY = 10
TEMP_MIN = 20
TEMP_MAX = 100
MIN_POINTS = 2
MAX_POINTS = 8
FAN_STOP_SAFETY_TEMP = 65.0
FAN_STOP_HYSTERESIS = 5.0

PRESETS: Dict[str, List[Dict[str, int]]] = {
    "0 dB": [{"temp": 45, "duty": 0}, {"temp": 52, "duty": 0}, {"temp": 58, "duty": 25},
             {"temp": 68, "duty": 40}, {"temp": 78, "duty": 65}, {"temp": 88, "duty": 100}],
    "Quiet": [{"temp": 45, "duty": 20}, {"temp": 55, "duty": 25}, {"temp": 65, "duty": 35},
              {"temp": 75, "duty": 50}, {"temp": 85, "duty": 75}, {"temp": 92, "duty": 100}],
    "Balanced": [{"temp": 40, "duty": 25}, {"temp": 55, "duty": 35}, {"temp": 65, "duty": 50},
                 {"temp": 75, "duty": 65}, {"temp": 82, "duty": 85}, {"temp": 90, "duty": 100}],
    "Cool": [{"temp": 40, "duty": 40}, {"temp": 55, "duty": 55}, {"temp": 65, "duty": 70},
             {"temp": 72, "duty": 85}, {"temp": 80, "duty": 100}, {"temp": 90, "duty": 100}],
}


def sanitize_curve(raw_pts, min_duty: int = MIN_PERCENT) -> List[Dict[str, int]]:
    if not isinstance(raw_pts, list):
        return [dict(p) for p in PRESETS["Balanced"]]
    pts = []
    for item in raw_pts:
        if not isinstance(item, dict):
            continue
        try:
            t = max(TEMP_MIN, min(TEMP_MAX, int(round(float(item["temp"])))))
            d = max(min_duty, min(100, int(round(float(item["duty"])))))
            pts.append({"temp": t, "duty": d})
        except (KeyError, TypeError, ValueError):
            continue
    pts.sort(key=lambda p: p["temp"])
    clean: List[Dict[str, int]] = []
    for p in pts:
        if not clean or p["temp"] > clean[-1]["temp"]:
            clean.append(p)
    if len(clean) < MIN_POINTS or len(clean) > MAX_POINTS:
        return [dict(p) for p in PRESETS["Balanced"]]
    return clean


VALID_SENSORS = ("cpu", "gpu", "max")


def default_sensor_for_fan(idx: int) -> str:
    if idx == 0:
        return "cpu"
    if idx == 1:
        return "gpu"
    return "max"


def make_default_fan_config(idx: int, min_duty: int = MIN_PERCENT) -> Dict:
    return {
        "mode": "curve",
        "fixed_duty": max(min_duty, 60),
        "sensor": default_sensor_for_fan(idx),
        "curve": sanitize_curve(PRESETS["Balanced"], min_duty=min_duty),
    }


def sanitize_fan_config(raw: Dict, idx: int, min_duty: int = MIN_PERCENT) -> Dict:
    if not isinstance(raw, dict):
        return make_default_fan_config(idx, min_duty=min_duty)
    mode = raw.get("mode") if raw.get("mode") in ("curve", "fixed") else "curve"
    sensor = raw.get("sensor") if raw.get("sensor") in VALID_SENSORS else default_sensor_for_fan(idx)
    try:
        fixed = max(min_duty, min(100, int(round(float(raw.get("fixed_duty", 60))))))
    except (TypeError, ValueError):
        fixed = max(min_duty, 60)
    curve = sanitize_curve(raw.get("curve", PRESETS["Balanced"]), min_duty=min_duty)
    return {"mode": mode, "fixed_duty": fixed, "sensor": sensor, "curve": curve}


def pick_sensor_temp(sensor: str, cpu_t: Optional[float], gpu_t: Optional[float]) -> Optional[float]:
    temps = [t for t in (cpu_t, gpu_t) if t is not None]
    if not temps:
        return None
    if sensor == "cpu" and cpu_t is not None:
        return cpu_t
    if sensor == "gpu" and gpu_t is not None:
        return gpu_t
    return max(temps)


def evaluate_curve(pts: List[Dict[str, int]], temp: float) -> int:
    if not pts:
        return 100
    if temp <= pts[0]["temp"]:
        return pts[0]["duty"]
    for a, b in zip(pts, pts[1:]):
        if temp <= b["temp"]:
            frac = (temp - a["temp"]) / (b["temp"] - a["temp"]) if b["temp"] > a["temp"] else 0.0
            return int(round(a["duty"] + frac * (b["duty"] - a["duty"])))
    return pts[-1]["duty"]


def read_cpu_power_watts() -> Optional[float]:
    path = "/sys/class/powercap/intel-rapl:0/energy_uj"
    if not os.path.exists(path):
        return None
    try:
        return float(open(path).read().strip())
    except (OSError, ValueError):
        return None


class FanDaemon:
    def __init__(self, socket_path: str = SOCKET_PATH):
        self.socket_path = socket_path
        self.lock = threading.Lock()
        self.stop_event = threading.Event()
        self.ec = AsusEC()
        self.ec_ok = False
        self.ec_error: Optional[str] = None

        # Control config (always starts OFF)
        self.enabled = False
        self.link_fans = True
        self.mode = "curve"  # "curve" or "fixed"
        self.fixed_duty = 60
        self.hysteresis = 3
        self.allow_fan_stop = False
        self.fan_stop_safety = True
        self.safety_override = False
        self.curve = [dict(p) for p in PRESETS["Balanced"]]
        self.fan_configs: List[Dict] = [make_default_fan_config(0), make_default_fan_config(1)]
        self.keep_alive = False  # if True, don't expire lease when client disconnects

        # Lease & runtime telemetry
        self.last_heartbeat = 0.0
        self.last_applied_duties: Optional[List[int]] = None
        self.last_hot_temp: Optional[float] = None
        self.last_fan_temps: List[Optional[float]] = []
        self.gpu_misses = 0
        self.sensor_misses = 0
        self.tick_count = 0

        self.last_energy_uj: Optional[float] = None
        self.last_energy_ts: float = 0.0

        self.status: Dict = {
            "ok": False,
            "error": "Starting...",
            "version": VERSION,
            "backend": "HealthyTable EC (0x25C/0x25D)",
            "table_version": 0,
            "fan_count": 0,
            "enabled": False,
            "active": False,
            "link_fans": self.link_fans,
            "mode": self.mode,
            "fixed_duty": self.fixed_duty,
            "hysteresis": self.hysteresis,
            "allow_fan_stop": self.allow_fan_stop,
            "fan_stop_safety": self.fan_stop_safety,
            "safety_override": False,
            "curve": self.curve,
            "fan_configs": [dict(fc) for fc in self.fan_configs],
            "cpu_temp": None,
            "gpu_temp": None,
            "cpu_power": None,
            "rpms": [],
            "target_duty": None,
            "target_duties": [],
            "ec_mode": None,
            "keep_alive": self.keep_alive,
        }

    def _open_ec(self) -> None:
        try:
            self.ec.open()
            self.ec_ok = True
            self.ec_error = None
        except Exception as ex:
            self.ec_ok = False
            self.ec_error = str(ex)

    def _sample_power(self) -> Optional[float]:
        now = time.monotonic()
        val = read_cpu_power_watts()
        if val is None:
            return None
        power = None
        if self.last_energy_uj is not None and now > self.last_energy_ts:
            diff = val - self.last_energy_uj
            if diff >= 0:
                watts = (diff / 1_000_000.0) / (now - self.last_energy_ts)
                if 0.0 < watts < 250.0:
                    power = round(watts, 1)
        self.last_energy_uj = val
        self.last_energy_ts = now
        return power

    def _release_locked(self) -> None:
        if self.ec_ok:
            try:
                self.ec.release()
            except Exception:
                pass
        self.last_applied_duties = None
        self.last_hot_temp = None
        self.last_fan_temps = []

    def _ensure_fan_configs(self, min_duty: int) -> None:
        n = max(1, self.ec.fan_count if self.ec_ok else len(self.fan_configs))
        while len(self.fan_configs) < n:
            self.fan_configs.append(make_default_fan_config(len(self.fan_configs), min_duty=min_duty))
        self.fan_configs = [
            sanitize_fan_config(fc, i, min_duty=min_duty) for i, fc in enumerate(self.fan_configs[:n])
        ]
        while len(self.last_fan_temps) < n:
            self.last_fan_temps.append(None)

    def control_loop(self) -> None:
        self._open_ec()
        while not self.stop_event.is_set():
            t0 = time.monotonic()
            with self.lock:
                self.tick_count += 1
                if not self.ec_ok:
                    self._open_ec()

                cpu_t = read_cpu_temp()
                gpu_t = None
                if self.gpu_misses < 5 or self.tick_count % 30 == 0:
                    gpu_t = read_gpu_temp()
                    self.gpu_misses = 0 if gpu_t is not None else self.gpu_misses + 1
                cpu_power = self._sample_power()

                rpms: List[int] = []
                ec_mode = None
                if self.ec_ok:
                    try:
                        ec_mode = self.ec.get_mode()
                        for i in range(self.ec.fan_count):
                            rpm, _ = self.ec.read_fan(i)
                            rpms.append(max(0, rpm))
                    except Exception as ex:
                        self.ec_ok = False
                        self.ec_error = f"EC read error: {ex}"

                # Check lease expiration
                lease_expired = (
                    self.enabled
                    and not self.keep_alive
                    and (time.monotonic() - self.last_heartbeat) > LEASE_TIMEOUT
                )
                if lease_expired:
                    self.enabled = False
                    self._release_locked()

                active = False
                target_duty: Optional[int] = None
                target_duties: List[Optional[int]] = []
                min_allowed = 0 if self.allow_fan_stop else MIN_PERCENT
                temps = [t for t in (cpu_t, gpu_t) if t is not None]
                hot_now = max(temps) if temps else None
                n_fans = self.ec.fan_count if self.ec_ok else 0

                if self.ec_ok:
                    self._ensure_fan_configs(min_allowed)

                if self.enabled and self.ec_ok:
                    use_linked = self.link_fans or n_fans <= 1
                    if use_linked:
                        if self.mode == "fixed":
                            d = max(min_allowed, min(100, self.fixed_duty))
                            target_duties = [d] * n_fans
                            active = True
                        else:
                            if not temps:
                                self.sensor_misses += 1
                                if self.sensor_misses >= 3:
                                    self.enabled = False
                                    self._release_locked()
                            else:
                                self.sensor_misses = 0
                                hot = hot_now
                                assert hot is not None
                                eval_temp = hot
                                prev_d = self.last_applied_duties[0] if self.last_applied_duties else None
                                eff_hyst = max(self.hysteresis, int(FAN_STOP_HYSTERESIS)) if (
                                    self.allow_fan_stop and self.fan_stop_safety and prev_d not in (None, 0)
                                ) else self.hysteresis
                                if self.last_hot_temp is not None and hot < self.last_hot_temp:
                                    if (self.last_hot_temp - hot) < eff_hyst:
                                        eval_temp = self.last_hot_temp
                                    else:
                                        self.last_hot_temp = hot
                                else:
                                    self.last_hot_temp = hot
                                d = max(min_allowed, evaluate_curve(self.curve, eval_temp))
                                target_duties = [d] * n_fans
                                active = True

                        # Global 65°C safety cutoff in linked mode
                        if active and any(d == 0 for d in target_duties) and self.fan_stop_safety:
                            if hot_now is None or hot_now >= FAN_STOP_SAFETY_TEMP:
                                self.safety_override = True
                            elif self.safety_override and hot_now < (FAN_STOP_SAFETY_TEMP - FAN_STOP_HYSTERESIS):
                                self.safety_override = False
                        else:
                            self.safety_override = False
                    else:
                        # Independent per-fan mode
                        if not temps:
                            self.sensor_misses += 1
                            if self.sensor_misses >= 3:
                                self.enabled = False
                                self._release_locked()
                        else:
                            self.sensor_misses = 0
                            active = True
                            any_zero_hot = False
                            any_zero_cooling = False
                            for i in range(n_fans):
                                fc = self.fan_configs[i]
                                fan_temp = pick_sensor_temp(fc["sensor"], cpu_t, gpu_t)
                                if fc["mode"] == "fixed":
                                    d = max(min_allowed, min(100, int(fc["fixed_duty"])))
                                else:
                                    assert fan_temp is not None
                                    eval_t = fan_temp
                                    prev_t = self.last_fan_temps[i]
                                    prev_d = self.last_applied_duties[i] if (
                                        self.last_applied_duties and i < len(self.last_applied_duties)
                                    ) else None
                                    eff_hyst = max(self.hysteresis, int(FAN_STOP_HYSTERESIS)) if (
                                        self.allow_fan_stop and self.fan_stop_safety and prev_d not in (None, 0)
                                    ) else self.hysteresis
                                    if prev_t is not None and fan_temp < prev_t:
                                        if (prev_t - fan_temp) < eff_hyst:
                                            eval_t = prev_t
                                        else:
                                            self.last_fan_temps[i] = fan_temp
                                    else:
                                        self.last_fan_temps[i] = fan_temp
                                    d = max(min_allowed, evaluate_curve(fc["curve"], eval_t))
                                target_duties.append(d)

                                # Independent per-fan 65°C safety cutoff on that fan's own sensor
                                if d == 0 and self.fan_stop_safety:
                                    if fan_temp is None or fan_temp >= FAN_STOP_SAFETY_TEMP:
                                        any_zero_hot = True
                                    elif fan_temp >= (FAN_STOP_SAFETY_TEMP - FAN_STOP_HYSTERESIS):
                                        any_zero_cooling = True

                            if any_zero_hot:
                                self.safety_override = True
                            elif self.safety_override and not any_zero_cooling:
                                self.safety_override = False

                    if active and target_duties:
                        target_duty = max(target_duties)

                    if active and self.safety_override:
                        # Hand control back to EC firmware curve while hot
                        if ec_mode == 1:
                            self._release_locked()
                            ec_mode = 0
                        active = False
                    elif active and target_duties:
                        duties_int = [int(d) for d in target_duties if d is not None]
                        reassert = (
                            self.last_applied_duties is None
                            or ec_mode != 1
                            or self.tick_count % REASSERT_EVERY == 0
                        )
                        if reassert or duties_int != self.last_applied_duties:
                            try:
                                self.ec.set_fans_percent(duties_int, reassert_mode=reassert, min_percent=min_allowed)
                                self.last_applied_duties = duties_int
                                ec_mode = 1
                            except Exception as ex:
                                self.ec_ok = False
                                self.ec_error = f"EC write error: {ex}"
                                active = False
                elif not self.enabled and self.ec_ok and ec_mode == 1:
                    self.safety_override = False
                    self._release_locked()
                    ec_mode = 0
                else:
                    self.safety_override = False

                self.status = {
                    "ok": self.ec_ok,
                    "error": self.ec_error,
                    "version": VERSION,
                    "backend": "HealthyTable EC (0x25C/0x25D)",
                    "table_version": self.ec.table_version if self.ec_ok else 0,
                    "fan_count": self.ec.fan_count if self.ec_ok else 0,
                    "enabled": self.enabled,
                    "active": active,
                    "link_fans": self.link_fans,
                    "mode": self.mode,
                    "fixed_duty": self.fixed_duty,
                    "hysteresis": self.hysteresis,
                    "allow_fan_stop": self.allow_fan_stop,
                    "fan_stop_safety": self.fan_stop_safety,
                    "safety_override": self.safety_override,
                    "curve": [dict(p) for p in self.curve],
                    "fan_configs": [
                        {
                            "mode": fc["mode"],
                            "fixed_duty": fc["fixed_duty"],
                            "sensor": fc["sensor"],
                            "curve": [dict(p) for p in fc["curve"]],
                        }
                        for fc in self.fan_configs
                    ],
                    "cpu_temp": round(cpu_t, 1) if cpu_t is not None else None,
                    "gpu_temp": round(gpu_t, 1) if gpu_t is not None else None,
                    "cpu_power": cpu_power,
                    "rpms": rpms,
                    "target_duty": target_duty,
                    "target_duties": target_duties,
                    "ec_mode": ec_mode,
                    "keep_alive": self.keep_alive,
                }

            elapsed = time.monotonic() - t0
            self.stop_event.wait(max(0.05, TICK_INTERVAL - elapsed))

        # Shutdown: always hand fans back to EC firmware
        with self.lock:
            self.enabled = False
            self._release_locked()
            self.ec.close()

    def handle_request(self, req: Dict) -> Dict:
        cmd = req.get("cmd", "")
        with self.lock:
            if cmd == "status":
                if req.get("heartbeat"):
                    self.last_heartbeat = time.monotonic()
                return dict(self.status)

            if cmd == "configure":
                self.last_heartbeat = time.monotonic()
                was_enabled = self.enabled
                if "enabled" in req:
                    self.enabled = bool(req["enabled"])
                if "keep_alive" in req:
                    self.keep_alive = bool(req["keep_alive"])
                if "link_fans" in req:
                    self.link_fans = bool(req["link_fans"])
                if "allow_fan_stop" in req:
                    self.allow_fan_stop = bool(req["allow_fan_stop"])
                    if not self.allow_fan_stop:
                        self.fan_stop_safety = True
                        self.safety_override = False
                if "fan_stop_safety" in req:
                    self.fan_stop_safety = bool(req["fan_stop_safety"]) if self.allow_fan_stop else True
                    if not self.fan_stop_safety:
                        self.safety_override = False
                min_allowed = 0 if self.allow_fan_stop else MIN_PERCENT
                if req.get("mode") in ("curve", "fixed"):
                    self.mode = req["mode"]
                if "fixed_duty" in req:
                    try:
                        self.fixed_duty = max(min_allowed, min(100, int(round(float(req["fixed_duty"])))))
                    except (TypeError, ValueError):
                        pass
                else:
                    self.fixed_duty = max(min_allowed, self.fixed_duty)
                if "hysteresis" in req:
                    try:
                        self.hysteresis = max(0, min(10, int(round(float(req["hysteresis"])))))
                    except (TypeError, ValueError):
                        pass
                if "curve" in req:
                    self.curve = sanitize_curve(req["curve"], min_duty=min_allowed)
                    self.last_hot_temp = None
                else:
                    self.curve = sanitize_curve(self.curve, min_duty=min_allowed)
                if "fan_configs" in req and isinstance(req["fan_configs"], list):
                    self.fan_configs = [
                        sanitize_fan_config(fc, i, min_duty=min_allowed)
                        for i, fc in enumerate(req["fan_configs"])
                    ]
                    self.last_fan_temps = [None] * len(self.fan_configs)
                else:
                    self._ensure_fan_configs(min_allowed)
                if "preset" in req and req["preset"] in PRESETS:
                    self.curve = sanitize_curve(PRESETS[req["preset"]], min_duty=min_allowed)
                    self.mode = "curve"
                    self.last_hot_temp = None

                if was_enabled and not self.enabled:
                    self.safety_override = False
                    self._release_locked()
                elif self.enabled and self.ec_ok:
                    # Force immediate apply on next tick
                    self.last_applied_duties = None
                return dict(self.status)

            if cmd == "release":
                self.enabled = False
                self._release_locked()
                self.status["enabled"] = False
                self.status["active"] = False
                return dict(self.status)

            return {"ok": False, "error": f"Unknown command: {cmd}"}

    def _prepare_socket(self) -> socket.socket:
        sock_dir = os.path.dirname(self.socket_path)
        os.makedirs(sock_dir, mode=0o755, exist_ok=True)
        if os.path.exists(self.socket_path):
            os.unlink(self.socket_path)

        srv = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        srv.bind(self.socket_path)
        # Allow wheel / sudo / fanpilot group members to connect without root
        target_group = os.environ.get("FANPILOT_GROUP")
        gid = None
        for gname in ([target_group] if target_group else ["fanpilot", "wheel", "sudo"]):
            if not gname:
                continue
            try:
                gid = grp.getgrnam(gname).gr_gid
                break
            except KeyError:
                continue
        if gid is not None:
            os.chown(self.socket_path, 0, gid)
            os.chmod(self.socket_path, 0o660)
        else:
            os.chmod(self.socket_path, 0o666)
        srv.listen(8)
        srv.settimeout(1.0)
        return srv

    def _serve_client(self, conn: socket.socket) -> None:
        conn.settimeout(3.0)
        try:
            buf = b""
            while not self.stop_event.is_set():
                chunk = conn.recv(4096)
                if not chunk:
                    break
                buf += chunk
                if b"\n" in buf:
                    line, _ = buf.split(b"\n", 1)
                    try:
                        req = json.loads(line.decode("utf-8"))
                        resp = self.handle_request(req)
                    except Exception as ex:
                        resp = {"ok": False, "error": str(ex)}
                    conn.sendall((json.dumps(resp) + "\n").encode("utf-8"))
                    break
        except Exception:
            pass
        finally:
            try:
                conn.close()
            except Exception:
                pass

    def run(self) -> int:
        if os.geteuid() != 0:
            print("Error: fanpilotd must run as root.", file=sys.stderr)
            return 1

        def _stop(_sig, _frame):
            self.stop_event.set()

        signal.signal(signal.SIGINT, _stop)
        signal.signal(signal.SIGTERM, _stop)

        srv = self._prepare_socket()
        loop = threading.Thread(target=self.control_loop, daemon=True)
        loop.start()
        print(f"fanpilotd {VERSION} listening on {self.socket_path}", flush=True)

        try:
            while not self.stop_event.is_set():
                try:
                    conn, _ = srv.accept()
                except socket.timeout:
                    continue
                except OSError:
                    break
                threading.Thread(target=self._serve_client, args=(conn,), daemon=True).start()
        finally:
            self.stop_event.set()
            try:
                srv.close()
            except Exception:
                pass
            if os.path.exists(self.socket_path):
                try:
                    os.unlink(self.socket_path)
                except OSError:
                    pass
            loop.join(timeout=3.0)
            print("fanpilotd stopped cleanly (fans returned to EC auto).", flush=True)
        return 0


if __name__ == "__main__":
    raise SystemExit(FanDaemon().run())
