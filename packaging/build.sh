#!/usr/bin/env bash
# Makes the download for one system in dist/. Works in Git Bash on Windows, on macOS and on Linux.
# Usage: packaging/build.sh <win-x64|linux-x64|linux-arm64|osx-x64|osx-arm64> [version]
# Needs the .NET 10 SDK, Node 22 or newer and, for Windows, curl. DOTNET=/path/to/dotnet picks another SDK.
set -euo pipefail
cd "$(dirname "$0")/.."
rid=${1:?which system? for example linux-x64}
version=${2:-0.0.0-dev}
case $rid in win-x64|linux-x64|linux-arm64|osx-x64|osx-arm64) ;; *) echo "unknown system: $rid" >&2; exit 2;; esac
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] || { echo "not a version: $version" >&2; exit 2; }
dotnet=${DOTNET:-dotnet}
work=dist/work/$rid
app=$work/iptv-dvr
rm -rf "$work"
mkdir -p "$app"

if [[ -z ${SKIP_UI:-} ]]; then (cd ui && npm ci --no-audit --no-fund && npm run build); fi

options=(-c Release -r "$rid" --self-contained -p:Version="$version" -p:DebugType=none -p:DebugSymbols=false)
[[ $rid == win-* ]] && options+=(-p:Windowless=true)
"$dotnet" publish src/Dvr.Host "${options[@]}" -o "$app"
cp LICENSE THIRD-PARTY.md README.md "$app/"
# Only a published download knows where to look for newer versions.
[[ -z ${GITHUB_REPOSITORY:-} ]] || printf '{"system":"%s","repository":"%s"}\n' "$rid" "$GITHUB_REPOSITORY" > "$app/update.json"
[[ -f "$app/wwwroot/index.html" ]] && ls "$app"/wwwroot/assets/*.js >/dev/null

check() { # file, sha256
  local sum
  if command -v sha256sum >/dev/null; then sum=$(sha256sum "$1"); else sum=$(shasum -a 256 "$1"); fi
  [[ ${sum%% *} == "$2" ]] || { echo "$1 is not the file that was expected" >&2; exit 1; }
}

# What belongs to the app. Updating and removing it leaves everything else in its folder alone.
list() { (cd "$app" && : > files.txt && find . -type f | sed 's|^\./||' | LC_ALL=C sort > ../files.txt && mv ../files.txt files.txt); }

case $rid in
  win-x64)
    source packaging/windows/ffmpeg.env
    mkdir -p dist/downloads "$app/tools"
    zip=dist/downloads/$FFMPEG_FILE
    [[ -f $zip ]] || { curl -fsSL --retry 3 -o "$zip.part" "$FFMPEG_URL"; mv "$zip.part" "$zip"; }
    check "$zip" "$FFMPEG_SHA256"
    # Windows' own tar reads zip files; the one in Git Bash doesn't.
    unpack=$work/ffmpeg; mkdir -p "$unpack"
    if command -v unzip >/dev/null; then unzip -q "$zip" -d "$unpack"; else "${SYSTEMROOT//\\//}/System32/tar.exe" -xf "$zip" -C "$unpack"; fi
    mkdir -p "$app/tools/ffmpeg"
    cp "$unpack"/*/bin/{ffmpeg.exe,ffprobe.exe,*.dll} "$unpack"/*/LICENSE.txt "$app/tools/ffmpeg/"
    cp packaging/windows/{Install-Service.ps1,Remove-Service.ps1} "$app/"
    list
    out=dist/iptv-dvr-$version-$rid.zip; rm -f "$out"
    (cd "$work" && if command -v zip >/dev/null; then zip -qr "../../../$out" iptv-dvr; else "${SYSTEMROOT//\\//}/System32/tar.exe" -a -cf "../../../$out" iptv-dvr; fi)
    ;;
  linux-*|osx-*)
    [[ $rid == linux-* ]] && cp packaging/linux/{install.sh,uninstall.sh,iptv-dvr.service} "$app/" || cp packaging/macos/{install.sh,uninstall.sh,iptv-dvr.plist} "$app/"
    chmod 755 "$app/Dvr.Host" "$app"/*.sh
    list
    out=dist/iptv-dvr-$version-$rid.tar.gz
    # Windows doesn't keep track of which files are programs, so the archive says it.
    if tar --version 2>/dev/null | grep -q GNU; then
      tar -C "$work" --owner=0 --group=0 --mode='u=rwX,go=rX' --exclude='iptv-dvr/Dvr.Host' --exclude='*.sh' -cf "$work/app.tar" iptv-dvr
      tar -C "$work" --owner=0 --group=0 --mode=755 -rf "$work/app.tar" iptv-dvr/Dvr.Host iptv-dvr/install.sh iptv-dvr/uninstall.sh
      gzip -9c "$work/app.tar" > "$out"
    else tar -C "$work" -czf "$out" iptv-dvr; fi
    ;;
esac
echo "$out"
