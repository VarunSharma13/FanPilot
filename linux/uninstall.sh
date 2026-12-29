#!/usr/bin/env bash
set -euo pipefail

# FanPilot for Linux - clean uninstaller
# Stops fanpilotd (returning fans to EC automatic control) and removes all installed files.

if [[ $EUID -ne 0 ]]; then
  echo "Please run as root: sudo ./uninstall.sh"
  exit 1
fi

echo "==> Stopping and disabling fanpilotd.service (returns fans to EC auto)..."
if systemctl list-unit-files | grep -q '^fanpilotd\.service'; then
  systemctl disable --now fanpilotd.service || true
fi

echo "==> Removing systemd unit, launchers, desktop entry, and /opt/fanpilot..."
rm -f /etc/systemd/system/fanpilotd.service
rm -f /usr/local/bin/fanpilot
rm -f /usr/local/bin/fanpilot-gui
rm -f /usr/share/applications/fanpilot.desktop
rm -rf /opt/fanpilot
rm -rf /run/fanpilot

systemctl daemon-reload

echo "FanPilot for Linux uninstalled cleanly."
