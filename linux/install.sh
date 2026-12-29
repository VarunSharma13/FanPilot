#!/usr/bin/env bash
set -euo pipefail

# FanPilot for Linux - one-command installer
# Installs the root EC daemon (fanpilotd), systemd unit, CLI, GUI, and desktop entry.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
INSTALL_DIR="/opt/fanpilot"
UNIT_PATH="/etc/systemd/system/fanpilotd.service"
DESKTOP_PATH="/usr/share/applications/fanpilot.desktop"
CLI_BIN="/usr/local/bin/fanpilot"
GUI_BIN="/usr/local/bin/fanpilot-gui"

if [[ $EUID -ne 0 ]]; then
  echo "Please run as root: sudo ./install.sh"
  exit 1
fi

echo "==> Checking Python 3 and Qt6 bindings (PySide6 or PyQt6)..."
if ! command -v python3 >/dev/null 2>&1; then
  echo "Error: python3 is required."
  exit 1
fi

if ! python3 -c "from PySide6.QtWidgets import QApplication" >/dev/null 2>&1 && \
   ! python3 -c "from PyQt6.QtWidgets import QApplication" >/dev/null 2>&1; then
  echo "Qt6 bindings not found. Attempting to install via package manager..."
  if command -v pacman >/dev/null 2>&1; then
    pacman -S --needed --noconfirm pyside6
  elif command -v apt-get >/dev/null 2>&1; then
    apt-get update && apt-get install -y python3-pyqt6
  elif command -v dnf >/dev/null 2>&1; then
    dnf install -y python3-pyqt6
  else
    echo "Please install PySide6 or PyQt6 manually for your distro, then re-run install.sh."
    exit 1
  fi
fi

echo "==> Running read-only EC compatibility check..."
if ! python3 "$SCRIPT_DIR/fanpilot.py" status; then
  echo ""
  echo "Error: EC compatibility check failed. Aborting install without enabling the service."
  exit 1
fi

echo "==> Installing files to $INSTALL_DIR..."
mkdir -p "$INSTALL_DIR"
install -m 755 "$SCRIPT_DIR/fanpilot.py" "$INSTALL_DIR/fanpilot.py"
install -m 755 "$SCRIPT_DIR/fanpilotd.py" "$INSTALL_DIR/fanpilotd.py"
install -m 755 "$SCRIPT_DIR/fanpilot_gui.py" "$INSTALL_DIR/fanpilot_gui.py"
if [[ -f "$REPO_ROOT/Assets/logo.png" ]]; then
  install -m 644 "$REPO_ROOT/Assets/logo.png" "$INSTALL_DIR/logo.png"
fi

echo "==> Installing CLI & GUI launchers..."
cat <<EOF > "$CLI_BIN"
#!/usr/bin/env bash
exec /usr/bin/python3 "$INSTALL_DIR/fanpilot.py" "\$@"
EOF
chmod 755 "$CLI_BIN"

cat <<EOF > "$GUI_BIN"
#!/usr/bin/env bash
exec /usr/bin/python3 "$INSTALL_DIR/fanpilot_gui.py" "\$@"
EOF
chmod 755 "$GUI_BIN"

echo "==> Installing desktop entry..."
install -m 644 "$SCRIPT_DIR/fanpilot.desktop" "$DESKTOP_PATH"

echo "==> Installing and starting fanpilotd.service..."
install -m 644 "$SCRIPT_DIR/fanpilotd.service" "$UNIT_PATH"
systemctl daemon-reload
systemctl enable fanpilotd.service
systemctl restart fanpilotd.service

echo ""
echo "FanPilot for Linux installed successfully!"
echo "  - Launch GUI:  fanpilot-gui   (or find 'FanPilot' in your app menu)"
echo "  - CLI status:  sudo fanpilot status"
echo "  - Service log: journalctl -u fanpilotd -f"
echo "  - Uninstall:   sudo $SCRIPT_DIR/uninstall.sh"
