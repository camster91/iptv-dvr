#!/bin/sh
# Installs or updates the DVR for you. It starts when you sign in. Run it from the unpacked folder: ./install.sh
# App: ~/Applications/IPTV-DVR   Settings and account: ~/Library/Application Support/IPTV-DVR
set -eu
[ "$(id -u)" != 0 ] || { echo "Run this without sudo." >&2; exit 1; }
here=$(cd "$(dirname "$0")" && pwd)
app="$HOME/Applications/IPTV-DVR"
plist="$HOME/Library/LaunchAgents/io.github.iptv-dvr.plist"
[ -x "$here/Dvr.Host" ] || { echo "Dvr.Host is not next to this script." >&2; exit 1; }
[ "$here" != "$app" ] || { echo "Run this from the folder you unpacked." >&2; exit 1; }
[ -x /opt/homebrew/bin/ffmpeg ] || [ -x /usr/local/bin/ffmpeg ] || command -v ffmpeg >/dev/null || echo "Note: ffmpeg is missing. Install it (brew install ffmpeg), then restart the DVR."

launchctl bootout "gui/$(id -u)" "$plist" 2>/dev/null || true
mkdir -p "$HOME/Applications" "$HOME/Library/LaunchAgents"
rm -rf "$app.new"
cp -R "$here" "$app.new"
# The app isn't signed by Apple. You chose to run it by starting this script.
xattr -dr com.apple.quarantine "$app.new" 2>/dev/null || true
rm -rf "$app"
mv "$app.new" "$app"
sed "s|@APP@|$app|g" "$here/iptv-dvr.plist" > "$plist"
launchctl bootstrap "gui/$(id -u)" "$plist"
echo "The DVR is running. Open http://localhost:18743 in your browser."
