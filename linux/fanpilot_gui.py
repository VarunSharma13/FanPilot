#!/usr/bin/env python3
"""
FanPilot for Linux - Qt6 GUI (PySide6 or PyQt6) + system tray icon.

Runs unprivileged as the logged-in user and talks to the root fanpilotd daemon
over /run/fanpilot/fanpilot.sock (same security split as FanPilot on Windows).

Features:
  - Live CPU/GPU temperature, CPU power (W), and per-fan RPM with 90s sparklines
  - Interactive draggable fan curve editor + Quiet / Balanced / Cool presets
  - Fixed speed mode (20-100%) with slider and -/+ buttons
  - Dynamic system tray icon displaying live CPU temperature
  - Safe by default: fan control starts OFF on open and releases fans on Quit
"""

import collections
import json
import os
import socket
import sys
from typing import Deque, Dict, List, Optional

try:
    from PySide6.QtCore import QPointF, QRectF, Qt, QTimer, Signal as pyqtSignal
    from PySide6.QtNetwork import QLocalServer, QLocalSocket
    from PySide6.QtGui import (
        QAction,
        QBrush,
        QColor,
        QFont,
        QIcon,
        QLinearGradient,
        QPainter,
        QPainterPath,
        QPen,
        QPixmap,
    )
    from PySide6.QtWidgets import (
        QApplication,
        QCheckBox,
        QComboBox,
        QFrame,
        QGraphicsDropShadowEffect,
        QHBoxLayout,
        QLabel,
        QMainWindow,
        QMenu,
        QPushButton,
        QSlider,
        QStackedWidget,
        QSystemTrayIcon,
        QVBoxLayout,
        QWidget,
    )
except ImportError:
    from PyQt6.QtCore import QPointF, QRectF, Qt, QTimer, pyqtSignal
    from PyQt6.QtNetwork import QLocalServer, QLocalSocket
    from PyQt6.QtGui import (
        QAction,
        QBrush,
        QColor,
        QFont,
        QIcon,
        QLinearGradient,
        QPainter,
        QPainterPath,
        QPen,
        QPixmap,
    )
    from PyQt6.QtWidgets import (
        QApplication,
        QCheckBox,
        QComboBox,
        QFrame,
        QGraphicsDropShadowEffect,
        QHBoxLayout,
        QLabel,
        QMainWindow,
        QMenu,
        QPushButton,
        QSlider,
        QStackedWidget,
        QSystemTrayIcon,
        QVBoxLayout,
        QWidget,
    )

SOCKET_PATH = os.environ.get("FANPILOT_SOCKET", "/run/fanpilot/fanpilot.sock")
INSTANCE_SERVER_NAME = f"fanpilot-gui-{os.getuid()}"
CONFIG_PATH = os.path.expanduser("~/.config/fanpilot/settings.json")
AUTOSTART_PATH = os.path.expanduser("~/.config/autostart/fanpilot.desktop")
SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))

MIN_DUTY = 20
TEMP_MIN = 20
TEMP_MAX = 100
HISTORY_LEN = 90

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


def find_logo_path() -> Optional[str]:
    for p in (
        os.path.join(SCRIPT_DIR, "logo.png"),
        "/opt/fanpilot/logo.png",
        os.path.join(SCRIPT_DIR, "..", "Assets", "logo.png"),
    ):
        if os.path.exists(p):
            return p
    return None


def is_autostart_enabled() -> bool:
    return os.path.exists(AUTOSTART_PATH)


def set_autostart_enabled(enabled: bool) -> None:
    if enabled:
        os.makedirs(os.path.dirname(AUTOSTART_PATH), exist_ok=True)
        gui_bin = "/usr/local/bin/fanpilot-gui"
        exec_cmd = f"{gui_bin} --minimized" if os.path.exists(gui_bin) else f"{sys.executable} {os.path.abspath(__file__)} --minimized"
        icon_path = "/opt/fanpilot/logo.png" if os.path.exists("/opt/fanpilot/logo.png") else os.path.join(SCRIPT_DIR, "..", "Assets", "logo.png")
        content = (
            "[Desktop Entry]\n"
            "Type=Application\n"
            "Name=FanPilot\n"
            "Comment=Custom fan curves and fixed fan speed for ASUS laptops\n"
            f"Exec={exec_cmd}\n"
            f"Icon={icon_path}\n"
            "Terminal=false\n"
            "X-GNOME-Autostart-enabled=true\n"
        )
        with open(AUTOSTART_PATH, "w", encoding="utf-8") as f:
            f.write(content)
    else:
        if os.path.exists(AUTOSTART_PATH):
            try:
                os.unlink(AUTOSTART_PATH)
            except OSError:
                pass


def fan_label(idx: int, total: int) -> str:
    if total == 1:
        return "System Fan"
    if idx == 0:
        return "CPU Fan"
    if idx == 1:
        return "GPU Fan"
    if idx == 2:
        return "Mid Fan"
    return f"Fan {idx + 1}"


def default_sensor_for_fan(idx: int) -> str:
    if idx == 0:
        return "cpu"
    if idx == 1:
        return "gpu"
    return "max"


def make_default_fan_config(idx: int) -> Dict:
    return {
        "mode": "curve",
        "fixed_duty": 60,
        "sensor": default_sensor_for_fan(idx),
        "curve": [dict(p) for p in PRESETS["Balanced"]],
    }


def load_settings() -> Dict:
    defaults = {
        "link_fans": True,
        "mode": "curve",
        "curve": [dict(p) for p in PRESETS["Balanced"]],
        "fixed_duty": 60,
        "fan_configs": [make_default_fan_config(0), make_default_fan_config(1)],
        "selected_fan": 0,
        "keep_in_tray": True,
        "auto_enable": False,
        "allow_fan_stop": False,
        "fan_stop_safety": True,
        "window_width": 820,
        "window_height": 680,
    }
    try:
        with open(CONFIG_PATH, "r", encoding="utf-8") as f:
            data = json.load(f)
        if isinstance(data, dict):
            defaults.update(data)
    except Exception:
        pass

    # Normalize critical types so corrupt/partial files never break startup
    defaults["link_fans"] = bool(defaults.get("link_fans", True))
    defaults["keep_in_tray"] = bool(defaults.get("keep_in_tray", True))
    defaults["auto_enable"] = bool(defaults.get("auto_enable", False))
    defaults["allow_fan_stop"] = bool(defaults.get("allow_fan_stop", False))
    defaults["fan_stop_safety"] = bool(defaults.get("fan_stop_safety", True)) if defaults["allow_fan_stop"] else True
    defaults["mode"] = "fixed" if defaults.get("mode") == "fixed" else "curve"
    try:
        defaults["selected_fan"] = max(0, int(defaults.get("selected_fan", 0)))
    except Exception:
        defaults["selected_fan"] = 0
    min_d = 0 if defaults["allow_fan_stop"] else MIN_DUTY
    try:
        defaults["fixed_duty"] = max(min_d, min(100, int(defaults.get("fixed_duty", 60))))
    except Exception:
        defaults["fixed_duty"] = max(min_d, 60)
    if not isinstance(defaults.get("curve"), list) or not defaults["curve"]:
        defaults["curve"] = [dict(p) for p in PRESETS["Balanced"]]
    if not isinstance(defaults.get("fan_configs"), list) or not defaults["fan_configs"]:
        defaults["fan_configs"] = [make_default_fan_config(0), make_default_fan_config(1)]
    try:
        defaults["window_width"] = max(760, int(defaults.get("window_width", 820)))
        defaults["window_height"] = max(640, int(defaults.get("window_height", 680)))
    except Exception:
        defaults["window_width"], defaults["window_height"] = 820, 680
    return defaults


def save_settings(cfg: Dict) -> None:
    try:
        os.makedirs(os.path.dirname(CONFIG_PATH), exist_ok=True)
        tmp_path = f"{CONFIG_PATH}.tmp"
        with open(tmp_path, "w", encoding="utf-8") as f:
            json.dump(cfg, f, indent=2)
            f.flush()
            os.fsync(f.fileno())
        os.replace(tmp_path, CONFIG_PATH)
    except Exception:
        pass


def rpc(payload: Dict, timeout: float = 1.5) -> Optional[Dict]:
    try:
        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as s:
            s.settimeout(timeout)
            s.connect(SOCKET_PATH)
            s.sendall((json.dumps(payload) + "\n").encode("utf-8"))
            buf = b""
            while b"\n" not in buf:
                chunk = s.recv(4096)
                if not chunk:
                    break
                buf += chunk
            if buf:
                return json.loads(buf.split(b"\n", 1)[0].decode("utf-8"))
    except Exception:
        return None
    return None


def set_glow(widget: QWidget, active: bool, color: str = "#38bdf8", blur: float = 20.0, alpha: int = 190) -> None:
    if active:
        eff = QGraphicsDropShadowEffect(widget)
        c = QColor(color)
        c.setAlpha(alpha)
        eff.setColor(c)
        eff.setBlurRadius(blur)
        eff.setOffset(0, 0)
        widget.setGraphicsEffect(eff)
    else:
        widget.setGraphicsEffect(None)


def temp_color(temp: Optional[float]) -> QColor:
    if temp is None:
        return QColor("#7c8aa0")
    if temp < 60:
        return QColor("#38bdf8")  # cool cyan-blue
    if temp < 78:
        return QColor("#f59e0b")  # warm amber
    return QColor("#ef4444")      # hot red


def make_temp_tray_icon(temp: Optional[float], active: bool) -> QIcon:
    size = 64
    pix = QPixmap(size, size)
    pix.fill(Qt.GlobalColor.transparent)
    p = QPainter(pix)
    p.setRenderHint(QPainter.RenderHint.Antialiasing)

    bg = QColor("#0f172a") if not active else QColor("#1e293b")
    border = temp_color(temp) if active else QColor("#475569")
    p.setBrush(QBrush(bg))
    p.setPen(QPen(border, 4))
    p.drawRoundedRect(3, 3, size - 6, size - 6, 14, 14)

    text = f"{int(round(temp))}" if temp is not None else "--"
    font = QFont("Sans Serif", 24, QFont.Weight.Bold)
    p.setFont(font)
    p.setPen(temp_color(temp) if active else QColor("#cbd5e1"))
    p.drawText(QRectF(0, 2, size, size - 2), Qt.AlignmentFlag.AlignCenter, text)
    p.end()
    return QIcon(pix)


class Sparkline(QWidget):
    def __init__(self, color: str = "#38bdf8", min_v: float = 0.0, max_v: float = 100.0):
        super().__init__()
        self.color = QColor(color)
        self.min_v = min_v
        self.max_v = max_v
        self.values: Deque[float] = collections.deque(maxlen=HISTORY_LEN)
        self.setMinimumHeight(34)

    def push(self, val: Optional[float]) -> None:
        if val is not None:
            self.values.append(float(val))
            self.update()

    def paintEvent(self, _event) -> None:
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        w, h = self.width(), self.height()
        if len(self.values) < 2:
            p.setPen(QPen(QColor("#334155"), 1, Qt.PenStyle.DashLine))
            p.drawLine(0, h - 4, w, h - 4)
            return

        span = max(1.0, self.max_v - self.min_v)
        pts = []
        n = len(self.values)
        for i, v in enumerate(self.values):
            x = (i / (HISTORY_LEN - 1)) * w + (HISTORY_LEN - n) / (HISTORY_LEN - 1) * w
            y = h - 3 - max(0.0, min(1.0, (v - self.min_v) / span)) * (h - 6)
            pts.append(QPointF(x, y))

        path = QPainterPath()
        path.moveTo(pts[0])
        for pt in pts[1:]:
            path.lineTo(pt)

        fill = QPainterPath(path)
        fill.lineTo(pts[-1].x(), h)
        fill.lineTo(pts[0].x(), h)
        fill.closeSubpath()

        grad = QLinearGradient(0, 0, 0, h)
        c1 = QColor(self.color)
        c1.setAlpha(70)
        c2 = QColor(self.color)
        c2.setAlpha(0)
        grad.setColorAt(0, c1)
        grad.setColorAt(1, c2)
        p.fillPath(fill, grad)

        p.setPen(QPen(self.color, 2))
        p.drawPath(path)


class StatCard(QFrame):
    def __init__(self, title: str, color: str, unit: str = "", min_v: float = 0.0, max_v: float = 100.0):
        super().__init__()
        self.setObjectName("StatCard")
        self.base_color = color
        self.unit = unit
        lay = QVBoxLayout(self)
        lay.setContentsMargins(14, 11, 14, 9)
        lay.setSpacing(3)

        top = QHBoxLayout()
        top.setSpacing(6)
        self.dot = QLabel("●")
        self.dot.setStyleSheet(f"color: {color}; font-size: 9px;")
        self.title_lbl = QLabel(title.upper())
        self.title_lbl.setObjectName("CardTitle")
        top.addWidget(self.dot)
        top.addWidget(self.title_lbl)
        top.addStretch()
        lay.addLayout(top)

        val_row = QHBoxLayout()
        val_row.setSpacing(4)
        val_row.setContentsMargins(0, 0, 0, 0)
        self.val_lbl = QLabel("--")
        self.val_lbl.setObjectName("CardValue")
        self.val_lbl.setStyleSheet(f"color: {color};")
        self.unit_lbl = QLabel(unit)
        self.unit_lbl.setObjectName("CardUnit")
        self.unit_lbl.setAlignment(Qt.AlignmentFlag.AlignBottom)
        val_row.addWidget(self.val_lbl)
        val_row.addWidget(self.unit_lbl)
        val_row.addStretch()
        lay.addLayout(val_row)

        self.spark = Sparkline(color, min_v, max_v)
        lay.addWidget(self.spark)

    def set_value(self, text: str, num: Optional[float], color: Optional[str] = None) -> None:
        self.val_lbl.setText(text)
        c = color or self.base_color
        self.val_lbl.setStyleSheet(f"color: {c};")
        self.dot.setStyleSheet(f"color: {c}; font-size: 9px;")
        self.spark.color = QColor(c)
        self.spark.push(num)


class CurveEditor(QWidget):
    curve_changed = pyqtSignal(list)

    PAD_L = 44
    PAD_R = 18
    PAD_T = 18
    PAD_B = 34

    def __init__(self, points: List[Dict[str, int]], min_duty: int = MIN_DUTY):
        super().__init__()
        self.points = [dict(p) for p in points]
        self.min_duty = min_duty
        self.live_temp: Optional[float] = None
        self.live_duty: Optional[int] = None
        self.drag_idx: Optional[int] = None
        self.hover_idx: Optional[int] = None
        self.setMinimumHeight(220)
        self.setMouseTracking(True)

    def set_min_duty(self, min_duty: int) -> None:
        self.min_duty = min_duty
        changed = False
        for pt in self.points:
            if pt["duty"] < min_duty:
                pt["duty"] = min_duty
                changed = True
        self.update()
        if changed:
            self.curve_changed.emit([dict(p) for p in self.points])

    def set_points(self, points: List[Dict[str, int]]) -> None:
        self.points = sorted([dict(p) for p in points], key=lambda x: x["temp"])
        self.update()

    def set_live(self, temp: Optional[float], duty: Optional[int]) -> None:
        self.live_temp = temp
        self.live_duty = duty
        self.update()

    def _plot_rect(self) -> QRectF:
        return QRectF(
            self.PAD_L,
            self.PAD_T,
            max(10.0, self.width() - self.PAD_L - self.PAD_R),
            max(10.0, self.height() - self.PAD_T - self.PAD_B),
        )

    def _to_screen(self, temp: float, duty: float) -> QPointF:
        r = self._plot_rect()
        x = r.left() + ((temp - TEMP_MIN) / (TEMP_MAX - TEMP_MIN)) * r.width()
        y = r.bottom() - (duty / 100.0) * r.height()
        return QPointF(x, y)

    def _from_screen(self, pt: QPointF) -> tuple[int, int]:
        r = self._plot_rect()
        t = TEMP_MIN + ((pt.x() - r.left()) / r.width()) * (TEMP_MAX - TEMP_MIN)
        d = ((r.bottom() - pt.y()) / r.height()) * 100.0
        return (
            max(TEMP_MIN, min(TEMP_MAX, int(round(t)))),
            max(self.min_duty, min(100, int(round(d)))),
        )

    def _nearest_point(self, pos: QPointF, radius: float = 16.0) -> Optional[int]:
        best_i, best_d = None, radius
        for i, p in enumerate(self.points):
            sp = self._to_screen(p["temp"], p["duty"])
            dist = ((pos.x() - sp.x()) ** 2 + (pos.y() - sp.y()) ** 2) ** 0.5
            if dist <= best_d:
                best_d = dist
                best_i = i
        return best_i

    def mousePressEvent(self, event) -> None:
        if event.button() == Qt.MouseButton.LeftButton:
            self.drag_idx = self._nearest_point(event.position())
            self.update()

    def mouseMoveEvent(self, event) -> None:
        pos = event.position()
        if self.drag_idx is not None:
            t, d = self._from_screen(pos)
            # Keep strictly ordered relative to neighbors
            lo = self.points[self.drag_idx - 1]["temp"] + 2 if self.drag_idx > 0 else TEMP_MIN
            hi = self.points[self.drag_idx + 1]["temp"] - 2 if self.drag_idx < len(self.points) - 1 else TEMP_MAX
            self.points[self.drag_idx]["temp"] = max(lo, min(hi, t))
            self.points[self.drag_idx]["duty"] = d
            self.update()
            self.curve_changed.emit([dict(p) for p in self.points])
        else:
            idx = self._nearest_point(pos)
            if idx != self.hover_idx:
                self.hover_idx = idx
                self.setCursor(Qt.CursorShape.OpenHandCursor if idx is not None else Qt.CursorShape.ArrowCursor)
                self.update()

    def mouseReleaseEvent(self, _event) -> None:
        self.drag_idx = None
        self.update()

    def paintEvent(self, _event) -> None:
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        r = self._plot_rect()

        # Background
        plot_clip = QPainterPath()
        plot_clip.addRoundedRect(r, 10, 10)
        p.setBrush(QColor("#0a101d"))
        p.setPen(QPen(QColor("#1e293b"), 1))
        p.drawPath(plot_clip)

        # Reset brush so drawPath calls only stroke and never fill over the gradient
        p.setBrush(Qt.BrushStyle.NoBrush)

        # Grid + labels
        p.setFont(QFont("Sans Serif", 9))
        for d in range(0 if self.min_duty == 0 else 20, 101, 20):
            y = self._to_screen(TEMP_MIN, d).y()
            p.setPen(QPen(QColor("#1e293b"), 1, Qt.PenStyle.DashLine))
            p.drawLine(QPointF(r.left() + 1, y), QPointF(r.right() - 1, y))
            p.setPen(QColor("#64748b"))
            p.drawText(QRectF(0, y - 8, self.PAD_L - 9, 16),
                       Qt.AlignmentFlag.AlignRight | Qt.AlignmentFlag.AlignVCenter, f"{d}%")

        for t in range(20, 101, 10):
            x = self._to_screen(t, 0).x()
            p.setPen(QPen(QColor("#1a2438"), 1, Qt.PenStyle.DotLine))
            p.drawLine(QPointF(x, r.top() + 1), QPointF(x, r.bottom() - 1))
            p.setPen(QColor("#64748b"))
            p.drawText(QRectF(x - 18, r.bottom() + 7, 36, 18),
                       Qt.AlignmentFlag.AlignCenter, f"{t}°C")

        # Clip shaded areas, gradient fill, and curve strokes to the rounded plot rect
        p.save()
        p.setClipPath(plot_clip)

        # Shade area below min duty when fan stop is disabled
        if self.min_duty > 0:
            y_min = self._to_screen(TEMP_MIN, self.min_duty).y()
            p.fillRect(QRectF(r.left(), y_min, r.width(), r.bottom() - y_min), QColor(239, 68, 68, 16))
        else:
            # Subtle highlight strip for 0% fan-stop line
            y0 = self._to_screen(TEMP_MIN, 0).y()
            p.setPen(QPen(QColor(245, 158, 11, 70), 2))
            p.drawLine(QPointF(r.left(), y0 - 1), QPointF(r.right(), y0 - 1))

        if not self.points:
            p.restore()
            return

        # Curve path (flat past both ends)
        screen_pts = [self._to_screen(TEMP_MIN, self.points[0]["duty"])]
        screen_pts += [self._to_screen(pt["temp"], pt["duty"]) for pt in self.points]
        screen_pts.append(self._to_screen(TEMP_MAX, self.points[-1]["duty"]))

        path = QPainterPath()
        path.moveTo(screen_pts[0])
        for sp in screen_pts[1:]:
            path.lineTo(sp)

        fill = QPainterPath(path)
        fill.lineTo(r.right(), r.bottom())
        fill.lineTo(r.left(), r.bottom())
        fill.closeSubpath()

        grad = QLinearGradient(0, r.top(), 0, r.bottom())
        grad.setColorAt(0, QColor(56, 189, 248, 95))
        grad.setColorAt(0.7, QColor(56, 189, 248, 22))
        grad.setColorAt(1, QColor(56, 189, 248, 4))
        p.fillPath(fill, grad)

        # Soft glow + crisp main stroke
        p.setPen(QPen(QColor(56, 189, 248, 55), 6))
        p.drawPath(path)
        p.setPen(QPen(QColor("#38bdf8"), 2.5))
        p.drawPath(path)

        p.restore()

        # Re-draw crisp border on top of clipped fill/stroke edges
        p.setBrush(Qt.BrushStyle.NoBrush)
        p.setPen(QPen(QColor("#1e293b"), 1))
        p.drawPath(plot_clip)

        # Live temperature crosshair + pill readout
        if self.live_temp is not None:
            lt = max(TEMP_MIN, min(TEMP_MAX, self.live_temp))
            lx = self._to_screen(lt, 0).x()
            p.setPen(QPen(QColor(245, 158, 11, 150), 1.5, Qt.PenStyle.DashLine))
            p.drawLine(QPointF(lx, r.top() + 2), QPointF(lx, r.bottom() - 2))
            if self.live_duty is not None:
                lp = self._to_screen(lt, self.live_duty)
                p.setBrush(QColor("#f59e0b"))
                p.setPen(QPen(QColor("#0a101d"), 2.5))
                p.drawEllipse(lp, 6.5, 6.5)

                tag = f"{int(round(self.live_temp))}°C · {self.live_duty}%"
                p.setFont(QFont("Sans Serif", 8, QFont.Weight.Bold))
                tw = 74
                th = 19
                tx = max(r.left() + 6, min(r.right() - tw - 6, lx - tw / 2))
                ty = r.top() + 8
                tag_rect = QRectF(tx, ty, tw, th)
                p.setBrush(QColor(15, 23, 42, 230))
                p.setPen(QPen(QColor("#f59e0b"), 1))
                p.drawRoundedRect(tag_rect, 9, 9)
                p.setPen(QColor("#fde68a"))
                p.drawText(tag_rect, Qt.AlignmentFlag.AlignCenter, tag)

        # Control points
        for i, pt in enumerate(self.points):
            sp = self._to_screen(pt["temp"], pt["duty"])
            active = i in (self.drag_idx, self.hover_idx)
            rad = 8.5 if active else 6
            p.setBrush(QColor("#f8fafc") if active else QColor("#38bdf8"))
            p.setPen(QPen(QColor("#0a101d"), 2.5))
            p.drawEllipse(sp, rad, rad)
            if active:
                lbl = f"{pt['temp']}°C → {pt['duty']}%"
                p.setFont(QFont("Sans Serif", 9, QFont.Weight.Bold))
                tw, th = 90, 22
                tx = min(r.right() - tw - 4, max(r.left() + 4, sp.x() - tw / 2))
                ty = max(r.top() + 30, sp.y() - th - 12)
                pill = QRectF(tx, ty, tw, th)
                p.setBrush(QColor(15, 23, 42, 240))
                p.setPen(QPen(QColor("#38bdf8"), 1.2))
                p.drawRoundedRect(pill, 6, 6)
                p.setPen(QColor("#f8fafc"))
                p.drawText(pill, Qt.AlignmentFlag.AlignCenter, lbl)


class FanPilotWindow(QMainWindow):
    def __init__(self):
        super().__init__()
        self.cfg = load_settings()
        self.enabled = False  # Safe default: starts OFF on launch
        self.quitting = False
        self.last_status: Optional[Dict] = None
        self.fan_count = 2
        self.selected_fan = max(0, int(self.cfg.get("selected_fan", 0)))
        self.fan_tab_btns: List[QPushButton] = []
        self.fan_cards: List[StatCard] = []

        self.setWindowTitle("FanPilot")
        self.setMinimumSize(760, 640)
        self.resize(int(self.cfg.get("window_width", 820)), int(self.cfg.get("window_height", 680)))

        logo_path = find_logo_path()
        if logo_path:
            self.setWindowIcon(QIcon(logo_path))

        self._build_ui()
        self._apply_style()
        self._build_tray()

        if self.cfg.get("auto_enable", False):
            self.toggle_btn.setChecked(True)
            self._on_toggle()

        self.timer = QTimer(self)
        self.timer.setInterval(1000)
        self.timer.timeout.connect(self._tick)
        self.timer.start()
        self._tick()

    def _build_ui(self) -> None:
        central = QWidget()
        central.setObjectName("CentralWidget")
        self.setCentralWidget(central)
        root = QVBoxLayout(central)
        root.setContentsMargins(20, 18, 20, 16)
        root.setSpacing(14)

        # Header
        hdr = QHBoxLayout()
        hdr.setSpacing(12)
        logo_lbl = QLabel()
        logo_file = find_logo_path()
        if logo_file:
            logo_lbl.setPixmap(QIcon(logo_file).pixmap(36, 36))
            hdr.addWidget(logo_lbl)

        title_box = QVBoxLayout()
        title_box.setSpacing(1)
        title = QLabel("FanPilot")
        title.setObjectName("AppTitle")
        subtitle = QLabel("ASUS direct EC fan control for Linux")
        subtitle.setObjectName("AppSubtitle")
        title_box.addWidget(title)
        title_box.addWidget(subtitle)
        hdr.addLayout(title_box)
        hdr.addStretch()

        self.state_pill = QLabel("CONNECTING")
        self.state_pill.setObjectName("StatePill")
        hdr.addWidget(self.state_pill)

        self.toggle_btn = QPushButton("Fan control: OFF")
        self.toggle_btn.setCheckable(True)
        self.toggle_btn.setObjectName("ToggleBtn")
        self.toggle_btn.setCursor(Qt.CursorShape.PointingHandCursor)
        self.toggle_btn.clicked.connect(self._on_toggle)
        hdr.addWidget(self.toggle_btn)
        root.addLayout(hdr)

        # Stat cards row (fan cards adapt dynamically to 1/2/3+ fans)
        self.cards_row = QHBoxLayout()
        self.cards_row.setSpacing(10)
        self.card_cpu = StatCard("CPU Temp", "#38bdf8", "°C", 30, 100)
        self.card_gpu = StatCard("GPU Temp", "#a78bfa", "°C", 30, 100)
        self.card_pwr = StatCard("CPU Power", "#f59e0b", "W", 0, 100)
        for c in (self.card_cpu, self.card_gpu, self.card_pwr):
            self.cards_row.addWidget(c)
        self._rebuild_fan_cards(self.fan_count)
        root.addLayout(self.cards_row)

        # Mode switch bar
        mode_bar = QHBoxLayout()
        self.btn_mode_curve = QPushButton("Fan curve")
        self.btn_mode_fixed = QPushButton("Fixed speed")
        for b in (self.btn_mode_curve, self.btn_mode_fixed):
            b.setCheckable(True)
            b.setObjectName("ModeTab")
            b.setCursor(Qt.CursorShape.PointingHandCursor)
        self.btn_mode_curve.clicked.connect(lambda: self._set_mode("curve"))
        self.btn_mode_fixed.clicked.connect(lambda: self._set_mode("fixed"))
        mode_bar.addWidget(self.btn_mode_curve)
        mode_bar.addWidget(self.btn_mode_fixed)
        mode_bar.addStretch()

        self.link_fans_chk = QCheckBox("Link fans")
        self.link_fans_chk.setToolTip("When unchecked, configure each fan's curve, speed, and temperature sensor independently")
        self.link_fans_chk.setChecked(bool(self.cfg.get("link_fans", True)))
        self.link_fans_chk.stateChanged.connect(self._on_link_fans_chk)
        mode_bar.addWidget(self.link_fans_chk)
        root.addLayout(mode_bar)

        # Independent fan sub-tab bar (shown only when link_fans is OFF and fan_count > 1)
        self.fan_tab_bar = QWidget()
        self.fan_tab_lay = QHBoxLayout(self.fan_tab_bar)
        self.fan_tab_lay.setContentsMargins(0, 0, 0, 0)
        self.fan_tab_lay.setSpacing(8)
        self._rebuild_fan_tabs(self.fan_count)
        root.addWidget(self.fan_tab_bar)

        # Panel stack
        panel = QFrame()
        panel.setObjectName("Panel")
        panel_lay = QVBoxLayout(panel)
        panel_lay.setContentsMargins(16, 14, 16, 14)

        self.stack = QStackedWidget()
        panel_lay.addWidget(self.stack)
        root.addWidget(panel, 1)

        # Page 0: Curve editor
        curve_page = QWidget()
        c_lay = QVBoxLayout(curve_page)
        c_lay.setContentsMargins(0, 0, 0, 0)
        c_lay.setSpacing(10)

        preset_row = QHBoxLayout()
        preset_row.addWidget(QLabel("Presets:"))
        self.btn_preset_0db = QPushButton("0 dB")
        self.btn_preset_0db.setObjectName("PresetBtn")
        self.btn_preset_0db.clicked.connect(lambda: self._apply_preset("0 dB"))
        preset_row.addWidget(self.btn_preset_0db)
        for name in ("Quiet", "Balanced", "Cool"):
            pb = QPushButton(name)
            pb.setObjectName("PresetBtn")
            pb.clicked.connect(lambda _checked=False, n=name: self._apply_preset(n))
            preset_row.addWidget(pb)
        preset_row.addStretch()

        self.sensor_lbl = QLabel("Sensor:")
        self.sensor_combo = QComboBox()
        self.sensor_combo.addItem("CPU", "cpu")
        self.sensor_combo.addItem("GPU", "gpu")
        self.sensor_combo.addItem("Max (CPU/GPU)", "max")
        self.sensor_combo.setObjectName("SensorCombo")
        self.sensor_combo.currentIndexChanged.connect(self._on_sensor_changed)
        preset_row.addWidget(self.sensor_lbl)
        preset_row.addWidget(self.sensor_combo)

        self.curve_hint = QLabel("Drag points to customize • Minimum 20%")
        self.curve_hint.setObjectName("MutedText")
        preset_row.addWidget(self.curve_hint)
        c_lay.addLayout(preset_row)

        min_d = 0 if self.cfg.get("allow_fan_stop", False) else MIN_DUTY
        self.editor = CurveEditor(self.cfg["curve"], min_duty=min_d)
        self.editor.curve_changed.connect(self._on_curve_changed)
        c_lay.addWidget(self.editor, 1)
        self.stack.addWidget(curve_page)

        # Page 1: Fixed speed
        fixed_page = QWidget()
        f_lay = QVBoxLayout(fixed_page)
        f_lay.setAlignment(Qt.AlignmentFlag.AlignCenter)
        f_lay.setSpacing(14)

        self.fixed_lbl = QLabel(f"{self.cfg['fixed_duty']}%")
        self.fixed_lbl.setObjectName("FixedBig")
        self.fixed_lbl.setAlignment(Qt.AlignmentFlag.AlignCenter)
        f_lay.addWidget(self.fixed_lbl)

        self.fixed_rpm_lbl = QLabel("Measured: -- / -- RPM")
        self.fixed_rpm_lbl.setObjectName("MutedText")
        self.fixed_rpm_lbl.setAlignment(Qt.AlignmentFlag.AlignCenter)
        f_lay.addWidget(self.fixed_rpm_lbl)

        quick_row = QHBoxLayout()
        quick_row.setSpacing(8)
        quick_row.addStretch()
        self.quick_btns: Dict[int, QPushButton] = {}
        for pct in (0, 20, 40, 60, 80, 100):
            qb = QPushButton("0% Stop" if pct == 0 else "100% Max" if pct == 100 else f"{pct}%")
            qb.setObjectName("PresetBtn")
            qb.setCursor(Qt.CursorShape.PointingHandCursor)
            qb.clicked.connect(lambda _c=False, v=pct: self.slider.setValue(v))
            self.quick_btns[pct] = qb
            quick_row.addWidget(qb)
        quick_row.addStretch()
        f_lay.addLayout(quick_row)

        slider_row = QHBoxLayout()
        slider_row.setSpacing(10)
        btn_minus = QPushButton("−")
        btn_minus.setObjectName("StepBtn")
        btn_minus.setCursor(Qt.CursorShape.PointingHandCursor)
        btn_minus.clicked.connect(lambda: self.slider.setValue(self.slider.value() - 5))
        self.slider = QSlider(Qt.Orientation.Horizontal)
        self.slider.setRange(min_d, 100)
        self.slider.setValue(max(min_d, int(self.cfg["fixed_duty"])))
        self.slider.valueChanged.connect(self._on_fixed_changed)
        btn_plus = QPushButton("+")
        btn_plus.setObjectName("StepBtn")
        btn_plus.setCursor(Qt.CursorShape.PointingHandCursor)
        btn_plus.clicked.connect(lambda: self.slider.setValue(self.slider.value() + 5))
        slider_row.addWidget(btn_minus)
        slider_row.addWidget(self.slider, 1)
        slider_row.addWidget(btn_plus)
        f_lay.addLayout(slider_row)

        self.fixed_note = QLabel("Sets both fans to a constant speed. Closing or quitting hands fans back to ASUS firmware.")
        self.fixed_note.setObjectName("MutedText")
        self.fixed_note.setAlignment(Qt.AlignmentFlag.AlignCenter)
        f_lay.addWidget(self.fixed_note)
        self.stack.addWidget(fixed_page)

        # Options card (tidy grouped toggles)
        opts_card = QFrame()
        opts_card.setObjectName("OptsCard")
        opts_lay = QVBoxLayout(opts_card)
        opts_lay.setContentsMargins(14, 10, 14, 10)
        opts_lay.setSpacing(6)

        fs_row = QHBoxLayout()
        fs_row.setSpacing(18)
        self.fan_stop_chk = QCheckBox("Enable Fan Stop (0%)")
        self.fan_stop_chk.setChecked(bool(self.cfg.get("allow_fan_stop", False)))
        self.fan_stop_chk.stateChanged.connect(self._on_fan_stop_chk)
        fs_row.addWidget(self.fan_stop_chk)

        self.disable_cutoff_chk = QCheckBox("Disable 65°C safety cutoff")
        self.disable_cutoff_chk.setToolTip("Allows 0% fan speed at any temperature — use carefully!")
        self.disable_cutoff_chk.setChecked(not bool(self.cfg.get("fan_stop_safety", True)))
        self.disable_cutoff_chk.stateChanged.connect(self._on_disable_cutoff_chk)
        fs_row.addWidget(self.disable_cutoff_chk)
        fs_row.addStretch()
        opts_lay.addLayout(fs_row)

        app_row = QHBoxLayout()
        app_row.setSpacing(18)
        self.auto_enable_chk = QCheckBox("Auto-enable on launch")
        self.auto_enable_chk.setToolTip("Automatically turn Fan control ON using your saved settings when FanPilot opens")
        self.auto_enable_chk.setChecked(bool(self.cfg.get("auto_enable", False)))
        self.auto_enable_chk.stateChanged.connect(self._on_auto_enable_chk)
        app_row.addWidget(self.auto_enable_chk)

        self.autostart_chk = QCheckBox("Start at login")
        self.autostart_chk.setChecked(is_autostart_enabled())
        self.autostart_chk.stateChanged.connect(self._on_autostart_chk)
        app_row.addWidget(self.autostart_chk)

        self.tray_chk = QCheckBox("Keep in tray")
        self.tray_chk.setChecked(bool(self.cfg.get("keep_in_tray", True)))
        self.tray_chk.stateChanged.connect(self._on_tray_chk)
        app_row.addWidget(self.tray_chk)
        app_row.addStretch()
        opts_lay.addLayout(app_row)

        self.safety_warn_lbl = QLabel("⚠ Safety cutoff disabled — 0% fan speed will stay stopped even above 65°C.")
        self.safety_warn_lbl.setStyleSheet("color: #f59e0b; font-size: 11px; font-weight: 600;")
        opts_lay.addWidget(self.safety_warn_lbl)
        root.addWidget(opts_card)

        # Footer status line
        ftr = QHBoxLayout()
        self.status_lbl = QLabel("Connecting to fanpilotd...")
        self.status_lbl.setObjectName("MutedText")
        ftr.addWidget(self.status_lbl)
        ftr.addStretch()
        root.addLayout(ftr)

        self._load_active_target_ui()

    def _apply_style(self) -> None:
        self.setStyleSheet("""
            QMainWindow, #CentralWidget {
                background-color: #080d18;
                color: #e2e8f0;
                font-family: "Inter", "Segoe UI", "Sans Serif";
            }
            QWidget {
                color: #e2e8f0;
                font-family: "Inter", "Segoe UI", "Sans Serif";
            }
            QLabel, QCheckBox, Sparkline {
                background-color: transparent;
            }
            #AppTitle { font-size: 22px; font-weight: 700; color: #f8fafc; letter-spacing: 0.2px; }
            #AppSubtitle { font-size: 12px; color: #94a3b8; }
            #MutedText { font-size: 12px; color: #7c8aa0; }
            #StatePill {
                background-color: #111a2e;
                border: 1px solid #26344d;
                border-radius: 12px;
                padding: 5px 12px;
                font-size: 11px;
                font-weight: 700;
                color: #94a3b8;
                letter-spacing: 0.6px;
            }
            #StatCard {
                background-color: #0f172a;
                border: 1px solid #1e293b;
                border-radius: 12px;
            }
            #CardTitle { font-size: 10px; font-weight: 700; color: #94a3b8; letter-spacing: 1px; }
            #CardValue { font-size: 23px; font-weight: 700; }
            #CardUnit { font-size: 11px; font-weight: 600; color: #64748b; padding-bottom: 3px; }
            #Panel, #OptsCard {
                background-color: #0f172a;
                border: 1px solid #1e293b;
                border-radius: 12px;
            }
            #ToggleBtn {
                background-color: #162036;
                border: 1px solid #334155;
                border-radius: 19px;
                padding: 9px 22px;
                min-width: 148px;
                font-size: 13px;
                font-weight: 700;
                color: #cbd5e1;
            }
            #ToggleBtn:hover { border-color: #475569; }
            #ToggleBtn:checked {
                background: qlineargradient(x1:0, y1:0, x2:1, y2:0, stop:0 #0284c7, stop:1 #0ea5e9);
                border: 2px solid #7dd3fc;
                border-radius: 21px;
                padding: 10px 26px;
                min-width: 156px;
                font-size: 14px;
                color: #ffffff;
            }
            #ModeTab {
                background-color: transparent;
                border: 1px solid #1e293b;
                border-radius: 8px;
                padding: 7px 18px;
                color: #94a3b8;
                font-weight: 600;
            }
            #ModeTab:hover { color: #e2e8f0; border-color: #334155; }
            #ModeTab:checked {
                background: qlineargradient(x1:0, y1:0, x2:1, y2:0, stop:0 #0c3556, stop:1 #0f4c75);
                border: 2px solid #38bdf8;
                padding: 8px 20px;
                color: #ffffff;
                font-weight: 700;
            }
            #SensorCombo {
                background-color: #162036;
                border: 1px solid #2b3a55;
                border-radius: 7px;
                padding: 4px 10px;
                font-size: 12px;
                color: #e2e8f0;
                min-width: 112px;
            }
            #SensorCombo QAbstractItemView {
                background-color: #0f172a;
                border: 1px solid #334155;
                selection-background-color: #0284c7;
                color: #e2e8f0;
            }
            #PresetBtn {
                background-color: #162036;
                border: 1px solid #2b3a55;
                border-radius: 8px;
                padding: 5px 13px;
                color: #e2e8f0;
                font-size: 12px;
                font-weight: 600;
            }
            #PresetBtn:hover { border-color: #38bdf8; background-color: #1c2a44; }
            #FixedBig { font-size: 62px; font-weight: 700; color: #38bdf8; }
            #StepBtn {
                background-color: #162036;
                border: 1px solid #2b3a55;
                border-radius: 10px;
                width: 42px;
                height: 38px;
                font-size: 18px;
                font-weight: 700;
            }
            #StepBtn:hover { border-color: #38bdf8; background-color: #1c2a44; }
            QCheckBox { spacing: 8px; font-size: 12px; color: #94a3b8; }
            QCheckBox:checked { color: #f8fafc; font-weight: 600; }
            QCheckBox::indicator {
                width: 15px;
                height: 15px;
                border-radius: 4px;
                border: 1.5px solid #475569;
                background-color: #0b1220;
            }
            QCheckBox::indicator:hover {
                border-color: #38bdf8;
            }
            QCheckBox::indicator:checked {
                width: 17px;
                height: 17px;
                border-radius: 5px;
                background: qradialgradient(cx:0.5, cy:0.5, radius:0.7, fx:0.5, fy:0.5, stop:0 #7dd3fc, stop:0.6 #0ea5e9, stop:1 #0284c7);
                border: 2px solid #bae6fd;
            }
            QSlider::groove:horizontal {
                height: 9px;
                background: #1a2438;
                border-radius: 4px;
            }
            QSlider::sub-page:horizontal {
                background: qlineargradient(x1:0, y1:0, x2:1, y2:0, stop:0 #0284c7, stop:1 #38bdf8);
                border-radius: 4px;
            }
            QSlider::handle:horizontal {
                width: 22px;
                height: 22px;
                margin: -7px 0;
                border-radius: 11px;
                background: #f8fafc;
                border: 2.5px solid #38bdf8;
            }
        """)

    def _build_tray(self) -> None:
        self.tray = QSystemTrayIcon(make_temp_tray_icon(None, False), self)
        self.tray.setToolTip("FanPilot")
        menu = QMenu()

        act_show = QAction("Open FanPilot", self)
        act_show.triggered.connect(self._show_window)
        menu.addAction(act_show)

        self.act_toggle = QAction("Enable Fan Control", self)
        self.act_toggle.setCheckable(True)
        self.act_toggle.triggered.connect(self._tray_toggle)
        menu.addAction(self.act_toggle)

        menu.addSeparator()
        self.act_preset_0db = QAction("Preset: 0 dB", self)
        self.act_preset_0db.triggered.connect(lambda: self._tray_preset("0 dB"))
        menu.addAction(self.act_preset_0db)
        for name in ("Quiet", "Balanced", "Cool"):
            a = QAction(f"Preset: {name}", self)
            a.triggered.connect(lambda _c=False, n=name: self._tray_preset(n))
            menu.addAction(a)

        self.act_fan_stop = QAction("Fixed 0% (Fan Stop)", self)
        self.act_fan_stop.triggered.connect(self._tray_stop)
        menu.addAction(self.act_fan_stop)

        a_max = QAction("Fixed 100% (Max Cooling)", self)
        a_max.triggered.connect(self._tray_max)
        menu.addAction(a_max)

        menu.addSeparator()
        act_quit = QAction("Quit (restore EC auto)", self)
        act_quit.triggered.connect(self._quit_app)
        menu.addAction(act_quit)

        self.tray.setContextMenu(menu)
        self.tray.activated.connect(self._on_tray_activated)
        self._apply_fan_stop_ui()
        self.tray.show()

    def _show_window(self) -> None:
        self.showNormal()
        self.raise_()
        self.activateWindow()

    def _on_tray_activated(self, reason) -> None:
        if reason == QSystemTrayIcon.ActivationReason.Trigger:
            if self.isVisible():
                self.hide()
            else:
                self._show_window()

    def _ensure_fan_configs(self, count: int) -> None:
        fcs = self.cfg.setdefault("fan_configs", [])
        while len(fcs) < count:
            fcs.append(make_default_fan_config(len(fcs)))
        if len(fcs) > count:
            self.cfg["fan_configs"] = fcs[:count]

    def _rebuild_fan_cards(self, count: int) -> None:
        for c in self.fan_cards:
            self.cards_row.removeWidget(c)
            c.deleteLater()
        self.fan_cards = []
        for i in range(max(1, count)):
            card = StatCard(fan_label(i, count), "#34d399", "RPM", 0, 6500)
            self.fan_cards.append(card)
            self.cards_row.addWidget(card)

    def _rebuild_fan_tabs(self, count: int) -> None:
        while self.fan_tab_lay.count():
            item = self.fan_tab_lay.takeAt(0)
            w = item.widget()
            if w is not None:
                w.deleteLater()
        self.fan_tab_btns = []
        for i in range(max(1, count)):
            b = QPushButton(fan_label(i, count))
            b.setCheckable(True)
            b.setObjectName("ModeTab")
            b.setCursor(Qt.CursorShape.PointingHandCursor)
            b.clicked.connect(lambda _c=False, idx=i: self._select_fan(idx))
            self.fan_tab_btns.append(b)
            self.fan_tab_lay.addWidget(b)
        self.fan_tab_lay.addStretch()
        if self.selected_fan >= len(self.fan_tab_btns):
            self.selected_fan = 0
        if self.fan_tab_btns:
            self.fan_tab_btns[self.selected_fan].setChecked(True)

    def _is_linked(self) -> bool:
        return bool(self.cfg.get("link_fans", True)) or self.fan_count <= 1

    def _active_target(self) -> Dict:
        if self._is_linked():
            return self.cfg
        self._ensure_fan_configs(self.fan_count)
        return self.cfg["fan_configs"][self.selected_fan]

    def _load_active_target_ui(self) -> None:
        linked = self._is_linked()
        self.link_fans_chk.setVisible(self.fan_count > 1)
        self.fan_tab_bar.setVisible((not linked) and self.fan_count > 1)
        self.sensor_lbl.setVisible(not linked)
        self.sensor_combo.setVisible(not linked)

        for i, b in enumerate(self.fan_tab_btns):
            active = i == self.selected_fan
            b.setChecked(active)
            set_glow(b, active, "#38bdf8", blur=14.0, alpha=160)

        tgt = self._active_target()
        mode = "fixed" if tgt.get("mode") == "fixed" else "curve"
        self.btn_mode_curve.setChecked(mode == "curve")
        self.btn_mode_fixed.setChecked(mode == "fixed")
        set_glow(self.btn_mode_curve, mode == "curve", "#38bdf8", blur=16.0, alpha=170)
        set_glow(self.btn_mode_fixed, mode == "fixed", "#38bdf8", blur=16.0, alpha=170)
        self.stack.setCurrentIndex(1 if mode == "fixed" else 0)

        self.editor.set_points(tgt["curve"])
        min_d = 0 if self.cfg.get("allow_fan_stop", False) else MIN_DUTY
        val = max(min_d, int(tgt.get("fixed_duty", 60)))
        self.slider.blockSignals(True)
        self.slider.setRange(min_d, 100)
        self.slider.setValue(val)
        self.slider.blockSignals(False)
        self.fixed_lbl.setText(f"{val}%")
        self._update_fixed_note()

        if not linked:
            sensor = tgt.get("sensor", default_sensor_for_fan(self.selected_fan))
            idx = self.sensor_combo.findData(sensor)
            if idx >= 0:
                self.sensor_combo.blockSignals(True)
                self.sensor_combo.setCurrentIndex(idx)
                self.sensor_combo.blockSignals(False)

    def _select_fan(self, idx: int) -> None:
        self.selected_fan = max(0, min(self.fan_count - 1, idx))
        self.cfg["selected_fan"] = self.selected_fan
        save_settings(self.cfg)
        self._load_active_target_ui()

    def _on_link_fans_chk(self) -> None:
        self.cfg["link_fans"] = self.link_fans_chk.isChecked()
        self._ensure_fan_configs(self.fan_count)
        save_settings(self.cfg)
        self._load_active_target_ui()
        self._push_config()

    def _on_sensor_changed(self) -> None:
        if self._is_linked():
            return
        tgt = self._active_target()
        tgt["sensor"] = self.sensor_combo.currentData() or "max"
        save_settings(self.cfg)
        self._push_config()

    def _apply_fan_stop_ui(self) -> None:
        allow = bool(self.cfg.get("allow_fan_stop", False))
        safety = bool(self.cfg.get("fan_stop_safety", True))
        min_d = 0 if allow else MIN_DUTY

        self.btn_preset_0db.setVisible(allow)
        self.quick_btns[0].setVisible(allow)
        self.act_preset_0db.setVisible(allow)
        self.act_fan_stop.setVisible(allow)
        self.disable_cutoff_chk.setVisible(allow)
        self.safety_warn_lbl.setVisible(allow and not safety)

        self.curve_hint.setText(
            "Drag points to customize • Minimum 0% (Fan Stop)" if allow
            else "Drag points to customize • Minimum 20%"
        )
        self.editor.set_min_duty(min_d)
        self.slider.setRange(min_d, 100)
        if self.slider.value() < min_d:
            self.slider.setValue(min_d)
        self._update_fixed_note()

    def _update_fixed_note(self) -> None:
        if self.slider.value() == 0:
            if self.cfg.get("fan_stop_safety", True):
                self.fixed_note.setText("0% Fan Stop active. Safety cutoff hands fans back to EC auto at ≥65°C.")
            else:
                self.fixed_note.setText("⚠ 0% Fan Stop with safety cutoff DISABLED — fans stay stopped at all temps.")
        elif self._is_linked():
            self.fixed_note.setText("Sets all fans to a constant speed. Closing or quitting hands fans back to ASUS firmware.")
        else:
            name = fan_label(self.selected_fan, self.fan_count)
            self.fixed_note.setText(f"Sets {name} to a constant speed independently.")

    def _on_fan_stop_chk(self) -> None:
        allow = self.fan_stop_chk.isChecked()
        self.cfg["allow_fan_stop"] = allow
        if not allow:
            self.cfg["fan_stop_safety"] = True
            self.disable_cutoff_chk.blockSignals(True)
            self.disable_cutoff_chk.setChecked(False)
            self.disable_cutoff_chk.blockSignals(False)
            self.cfg["fixed_duty"] = max(MIN_DUTY, int(self.cfg["fixed_duty"]))
            self.cfg["curve"] = [
                {"temp": p["temp"], "duty": max(MIN_DUTY, p["duty"])} for p in self.cfg["curve"]
            ]
            self._ensure_fan_configs(self.fan_count)
            for fc in self.cfg["fan_configs"]:
                fc["fixed_duty"] = max(MIN_DUTY, int(fc["fixed_duty"]))
                fc["curve"] = [{"temp": p["temp"], "duty": max(MIN_DUTY, p["duty"])} for p in fc["curve"]]
        save_settings(self.cfg)
        self._apply_fan_stop_ui()
        self._load_active_target_ui()
        self._push_config()

    def _on_disable_cutoff_chk(self) -> None:
        self.cfg["fan_stop_safety"] = not self.disable_cutoff_chk.isChecked()
        save_settings(self.cfg)
        self._apply_fan_stop_ui()
        self._push_config()

    def _on_auto_enable_chk(self) -> None:
        self.cfg["auto_enable"] = self.auto_enable_chk.isChecked()
        save_settings(self.cfg)

    def _on_autostart_chk(self) -> None:
        set_autostart_enabled(self.autostart_chk.isChecked())

    def _on_tray_chk(self) -> None:
        self.cfg["keep_in_tray"] = self.tray_chk.isChecked()
        save_settings(self.cfg)

    def _on_toggle(self) -> None:
        self.enabled = self.toggle_btn.isChecked()
        self.toggle_btn.setText("Fan control: ON" if self.enabled else "Fan control: OFF")
        set_glow(self.toggle_btn, self.enabled, "#38bdf8", blur=24.0, alpha=210)
        self.act_toggle.setChecked(self.enabled)
        self._push_config()

    def _tray_toggle(self) -> None:
        self.enabled = self.act_toggle.isChecked()
        self.toggle_btn.setChecked(self.enabled)
        self.toggle_btn.setText("Fan control: ON" if self.enabled else "Fan control: OFF")
        set_glow(self.toggle_btn, self.enabled, "#38bdf8", blur=24.0, alpha=210)
        self._push_config()

    def _ensure_linked_for_tray(self) -> None:
        if not self.cfg.get("link_fans", True):
            self.cfg["link_fans"] = True
            self.link_fans_chk.blockSignals(True)
            self.link_fans_chk.setChecked(True)
            self.link_fans_chk.blockSignals(False)
            self._load_active_target_ui()

    def _tray_preset(self, name: str) -> None:
        self._ensure_linked_for_tray()
        self._apply_preset(name)
        if not self.enabled:
            self.toggle_btn.setChecked(True)
            self._on_toggle()

    def _tray_fixed(self, duty: int) -> None:
        self._ensure_linked_for_tray()
        self.cfg["fixed_duty"] = duty
        self.slider.blockSignals(True)
        self.slider.setValue(duty)
        self.slider.blockSignals(False)
        self.fixed_lbl.setText(f"{duty}%")
        self._update_fixed_note()
        self._set_mode("fixed")
        if not self.enabled:
            self.toggle_btn.setChecked(True)
            self._on_toggle()

    def _tray_stop(self) -> None:
        if not self.cfg.get("allow_fan_stop", False):
            return
        self._tray_fixed(0)

    def _tray_max(self) -> None:
        self._tray_fixed(100)

    def _set_mode(self, mode: str, push: bool = True) -> None:
        mode = "fixed" if mode == "fixed" else "curve"
        tgt = self._active_target()
        tgt["mode"] = mode
        self.btn_mode_curve.setChecked(mode == "curve")
        self.btn_mode_fixed.setChecked(mode == "fixed")
        set_glow(self.btn_mode_curve, mode == "curve", "#38bdf8", blur=16.0, alpha=170)
        set_glow(self.btn_mode_fixed, mode == "fixed", "#38bdf8", blur=16.0, alpha=170)
        self.stack.setCurrentIndex(1 if mode == "fixed" else 0)
        save_settings(self.cfg)
        if push:
            self._push_config()

    def _apply_preset(self, name: str) -> None:
        pts = [dict(p) for p in PRESETS[name]]
        tgt = self._active_target()
        tgt["curve"] = pts
        self.editor.set_points(pts)
        self._set_mode("curve", push=False)
        save_settings(self.cfg)
        self._push_config()

    def _on_curve_changed(self, pts: List[Dict[str, int]]) -> None:
        tgt = self._active_target()
        tgt["curve"] = pts
        save_settings(self.cfg)
        if self.enabled and tgt.get("mode") == "curve":
            self._push_config()

    def _on_fixed_changed(self, val: int) -> None:
        tgt = self._active_target()
        tgt["fixed_duty"] = val
        self.fixed_lbl.setText(f"{val}%")
        self._update_fixed_note()
        save_settings(self.cfg)
        if self.enabled and tgt.get("mode") == "fixed":
            self._push_config()

    def _push_config(self) -> None:
        self._ensure_fan_configs(self.fan_count)
        rpc({
            "cmd": "configure",
            "enabled": self.enabled,
            "link_fans": bool(self.cfg.get("link_fans", True)),
            "mode": self.cfg["mode"],
            "fixed_duty": self.cfg["fixed_duty"],
            "curve": self.cfg["curve"],
            "fan_configs": self.cfg["fan_configs"],
            "allow_fan_stop": bool(self.cfg.get("allow_fan_stop", False)),
            "fan_stop_safety": bool(self.cfg.get("fan_stop_safety", True)),
        })

    def _tick(self) -> None:
        st = rpc({"cmd": "status", "heartbeat": self.enabled})
        if st is None:
            self.state_pill.setText("OFFLINE")
            self.state_pill.setStyleSheet(
                "background:#2a1215;border:1px solid #7f1d1d;border-radius:12px;"
                "padding:5px 12px;font-size:11px;font-weight:700;color:#fca5a5;"
            )
            self.status_lbl.setText("Daemon not running (start fanpilotd: sudo systemctl start fanpilotd)")
            self.tray.setIcon(make_temp_tray_icon(None, False))
            self.tray.setToolTip("FanPilot — daemon offline")
            return

        self.last_status = st
        cpu = st.get("cpu_temp")
        gpu = st.get("gpu_temp")
        pwr = st.get("cpu_power")
        rpms = st.get("rpms") or []
        target = st.get("target_duty")
        target_duties = st.get("target_duties") or []
        reported_fans = int(st.get("fan_count") or self.fan_count)

        if reported_fans >= 1 and reported_fans != self.fan_count:
            self.fan_count = reported_fans
            self._ensure_fan_configs(self.fan_count)
            self._rebuild_fan_cards(self.fan_count)
            self._rebuild_fan_tabs(self.fan_count)
            self._load_active_target_ui()

        self.card_cpu.set_value(f"{cpu:.0f}" if cpu is not None else "--", cpu, temp_color(cpu).name())
        self.card_gpu.set_value(f"{gpu:.0f}" if gpu is not None else "n/a", gpu, temp_color(gpu).name())
        self.card_pwr.set_value(f"{pwr:.1f}" if pwr is not None else "--", pwr)
        for i, card in enumerate(self.fan_cards):
            val = rpms[i] if i < len(rpms) else None
            card.set_value(f"{val}" if val is not None else "--", val)

        for i, b in enumerate(self.fan_tab_btns):
            base = fan_label(i, self.fan_count)
            r_txt = f"{rpms[i]} RPM" if i < len(rpms) else "--"
            d_txt = f" · {target_duties[i]}%" if i < len(target_duties) and target_duties[i] is not None else ""
            b.setText(f"{base}  ({r_txt}{d_txt})")

        rpm_tip = " / ".join(f"{r}" for r in rpms) if rpms else "-- / --"
        if self._is_linked():
            self.fixed_rpm_lbl.setText(f"Measured: {rpm_tip} RPM")
        else:
            sel_r = rpms[self.selected_fan] if self.selected_fan < len(rpms) else None
            self.fixed_rpm_lbl.setText(
                f"{fan_label(self.selected_fan, self.fan_count)}: {sel_r if sel_r is not None else '--'} RPM"
            )

        temps = [t for t in (cpu, gpu) if t is not None]
        if self._is_linked():
            live_t = max(temps) if temps else None
            live_d = target
        else:
            sensor = self._active_target().get("sensor", default_sensor_for_fan(self.selected_fan))
            if sensor == "cpu" and cpu is not None:
                live_t = cpu
            elif sensor == "gpu" and gpu is not None:
                live_t = gpu
            else:
                live_t = max(temps) if temps else None
            live_d = target_duties[self.selected_fan] if self.selected_fan < len(target_duties) else target
        self.editor.set_live(live_t, live_d)

        if st.get("ok"):
            if st.get("safety_override"):
                state = "Safety override (≥65°C) — EC auto"
                self.state_pill.setText("SAFETY ≥65°C")
                self.state_pill.setStyleSheet(
                    "background:#2a1f0b;border:1px solid #d97706;border-radius:12px;"
                    "padding:5px 12px;font-size:11px;font-weight:700;color:#fcd34d;"
                )
            elif st.get("active"):
                if self._is_linked() or len(target_duties) <= 1:
                    pill_txt = f"ACTIVE · {target}%"
                    state = f"Active ({target}%)"
                else:
                    parts = " / ".join(f"{d}%" for d in target_duties if d is not None)
                    pill_txt = f"ACTIVE · {parts}"
                    state = f"Active ({parts})"
                self.state_pill.setText(pill_txt)
                self.state_pill.setStyleSheet(
                    "background:#0c2233;border:1px solid #0284c7;border-radius:12px;"
                    "padding:5px 12px;font-size:11px;font-weight:700;color:#7dd3fc;"
                )
            else:
                state = "Auto (EC firmware)"
                self.state_pill.setText("EC AUTO")
                self.state_pill.setStyleSheet(
                    "background:#111a2e;border:1px solid #26344d;border-radius:12px;"
                    "padding:5px 12px;font-size:11px;font-weight:700;color:#94a3b8;"
                )
            self.status_lbl.setText(
                f"{state} • HealthyTable v{st.get('table_version')} • {st.get('fan_count')} fans"
            )
        else:
            self.state_pill.setText("EC ERROR")
            self.status_lbl.setText(f"EC error: {st.get('error')}")

        self.tray.setIcon(make_temp_tray_icon(cpu, bool(st.get("active"))))
        self.tray.setToolTip(f"FanPilot • CPU {cpu}°C • {rpm_tip} RPM")

    def _save_window_state(self) -> None:
        self.cfg["window_width"] = max(760, int(self.width()))
        self.cfg["window_height"] = max(640, int(self.height()))
        self.cfg["selected_fan"] = self.selected_fan
        save_settings(self.cfg)

    def closeEvent(self, event) -> None:
        self._save_window_state()
        if not self.quitting and self.tray_chk.isChecked() and self.tray.isVisible():
            event.ignore()
            self.hide()
            return
        self.quitting = True
        rpc({"cmd": "release"})
        self.tray.hide()
        event.accept()
        QApplication.quit()

    def _quit_app(self) -> None:
        self._save_window_state()
        self.quitting = True
        rpc({"cmd": "release"})
        self.tray.hide()
        QApplication.quit()


def _notify_existing_instance(server_name: str) -> bool:
    sock = QLocalSocket()
    sock.connectToServer(server_name)
    if sock.waitForConnected(250):
        sock.write(b"SHOW\n")
        sock.waitForBytesWritten(250)
        sock.disconnectFromServer()
        return True
    return False


def main() -> int:
    minimized = "--minimized" in sys.argv
    app = QApplication(sys.argv)
    app.setApplicationName("FanPilot")
    app.setApplicationDisplayName("FanPilot")
    app.setDesktopFileName("fanpilot")
    logo_path = find_logo_path()
    if logo_path:
        app.setWindowIcon(QIcon(logo_path))
    app.setQuitOnLastWindowClosed(False)

    # Single-instance check: focus the running window instead of opening a duplicate
    if _notify_existing_instance(INSTANCE_SERVER_NAME):
        return 0

    QLocalServer.removeServer(INSTANCE_SERVER_NAME)
    instance_server = QLocalServer(app)
    instance_server.listen(INSTANCE_SERVER_NAME)

    win = FanPilotWindow()

    def _on_new_instance() -> None:
        while instance_server.hasPendingConnections():
            conn = instance_server.nextPendingConnection()
            if conn is None:
                continue
            conn.readyRead.connect(lambda c=conn: (c.readAll(), win._show_window(), c.close()))
            conn.disconnected.connect(conn.deleteLater)
            # In case the client disconnects immediately after flushing
            if conn.bytesAvailable() > 0:
                conn.readAll()
                win._show_window()
                conn.close()

    instance_server.newConnection.connect(_on_new_instance)

    if not minimized:
        win.show()
    ret = app.exec()
    instance_server.close()
    QLocalServer.removeServer(INSTANCE_SERVER_NAME)
    return ret


if __name__ == "__main__":
    raise SystemExit(main())
