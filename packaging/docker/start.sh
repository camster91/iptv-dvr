#!/bin/sh
# Runs the DVR as PUID and PGID (1000 when not set), so the recordings belong to you and not to root.
set -eu
id=${PUID:-1000}
group=${PGID:-1000}
if [ "$(id -u)" = 0 ] && [ "$id" != 0 ]; then
    mkdir -p "$DVR_STATE_ROOT" "$DVR_MEDIA_ROOT"
    [ "$(stat -c %u "$DVR_STATE_ROOT")" = "$id" ] || chown -R "$id:$group" "$DVR_STATE_ROOT"
    [ "$(stat -c %u "$DVR_MEDIA_ROOT")" = "$id" ] || chown "$id:$group" "$DVR_MEDIA_ROOT"
    # Docker makes missing folders as root. Then the DVR couldn't add a Plex folder next to the recordings.
    around=$(dirname "$DVR_MEDIA_ROOT")
    if [ "$around" != / ] && [ "$(stat -c %u "$around")" = 0 ]; then chown "$id:$group" "$around"; fi
    export HOME="$DVR_STATE_ROOT"
    exec setpriv --reuid="$id" --regid="$group" --clear-groups /app/Dvr.Host
fi
exec /app/Dvr.Host
