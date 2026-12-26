#!/bin/sh
# Removes the app and the service. Settings (/var/lib/iptv-dvr) and recordings stay.
set -eu
[ "$(id -u)" = 0 ] || { echo "Run this with sudo." >&2; exit 1; }
systemctl disable --now iptv-dvr 2>/dev/null || true
rm -f /etc/systemd/system/iptv-dvr.service
systemctl daemon-reload
rm -rf /opt/iptv-dvr
echo "Removed. Your settings are still in /var/lib/iptv-dvr and your recordings where you kept them."
