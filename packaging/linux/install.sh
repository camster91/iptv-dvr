#!/bin/sh
# Installs or updates the DVR as a service. Run it from the unpacked folder: sudo ./install.sh
# App: /opt/iptv-dvr   Settings and account: /var/lib/iptv-dvr   Recordings: /srv/iptv-dvr until you choose another folder
set -eu
[ "$(id -u)" = 0 ] || { echo "Run this with sudo." >&2; exit 1; }
here=$(cd "$(dirname "$0")" && pwd)
[ -x "$here/Dvr.Host" ] || { echo "Dvr.Host is not next to this script." >&2; exit 1; }
[ "$here" != /opt/iptv-dvr ] || { echo "Run this from the folder you unpacked, not from /opt/iptv-dvr." >&2; exit 1; }

# The DVR records with ffmpeg and can't start without ICU, which knows the world's languages and time zones.
has_ffmpeg() { command -v ffmpeg >/dev/null && command -v ffprobe >/dev/null; }
has_icu() { PATH="$PATH:/sbin:/usr/sbin" ldconfig -p | grep -q libicuuc; }
if ! { has_ffmpeg && has_icu; } && command -v apt-get >/dev/null; then
    echo "Installing ffmpeg and ICU..."
    apt-get update -qq
    icu=$(apt-cache search --names-only '^libicu[0-9]+$' | cut -d' ' -f1 | sort -V | tail -n 1)
    DEBIAN_FRONTEND=noninteractive apt-get install -yqq --no-install-recommends ffmpeg $icu >/dev/null
fi
has_icu || { echo "Install the package libicu (or icu) first, then run this again." >&2; exit 1; }
has_ffmpeg || echo "Note: ffmpeg is missing. Install it, then restart the DVR: sudo systemctl restart iptv-dvr"

id iptv-dvr >/dev/null 2>&1 || useradd --system --user-group --home-dir /var/lib/iptv-dvr --shell /usr/sbin/nologin iptv-dvr
systemctl stop iptv-dvr 2>/dev/null || true
install -d -o iptv-dvr -g iptv-dvr -m 700 /var/lib/iptv-dvr
[ -d /srv/iptv-dvr ] || install -d -o iptv-dvr -g iptv-dvr -m 755 /srv/iptv-dvr
rm -rf /opt/iptv-dvr.new
cp -R "$here" /opt/iptv-dvr.new
chown -R root:root /opt/iptv-dvr.new
rm -rf /opt/iptv-dvr
mv /opt/iptv-dvr.new /opt/iptv-dvr
install -m 644 "$here/iptv-dvr.service" /etc/systemd/system/iptv-dvr.service
systemctl daemon-reload
systemctl enable --now iptv-dvr
echo "The DVR is running. Open http://localhost:18743 on this computer."
echo "No screen on this computer? See 'From another device' in README.md."
