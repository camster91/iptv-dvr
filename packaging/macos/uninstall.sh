#!/bin/sh
# Removes the app. Settings (~/Library/Application Support/IPTV-DVR) and recordings stay.
set -eu
plist="$HOME/Library/LaunchAgents/io.github.iptv-dvr.plist"
launchctl bootout "gui/$(id -u)" "$plist" 2>/dev/null || true
rm -f "$plist"
rm -rf "$HOME/Applications/IPTV-DVR"
echo "Removed. Your settings and recordings are still there."
