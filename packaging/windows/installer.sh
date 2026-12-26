#!/usr/bin/env bash
# Makes the Windows installer from what packaging/build.sh win-x64 left in dist/work.
# Inno Setup comes from NuGet, so nothing is installed on this computer.
# Usage: packaging/windows/installer.sh [version]
set -euo pipefail
cd "$(dirname "$0")/../.."
version=${1:-0.0.0-dev}
source packaging/windows/inno.env
mkdir -p dist/downloads dist/work/inno
package=dist/downloads/innosetup-$INNO_VERSION.zip
[[ -f $package ]] || { curl -fsSL --retry 3 -o "$package.part" "https://www.nuget.org/api/v2/package/Tools.InnoSetup/$INNO_VERSION"; mv "$package.part" "$package"; }
[[ $(sha256sum "$package" | cut -d' ' -f1) == "$INNO_SHA256" ]] || { echo "Inno Setup is not the file that was expected" >&2; exit 1; }
rm -rf dist/work/inno; mkdir -p dist/work/inno
if command -v unzip >/dev/null; then unzip -q "$package" -d dist/work/inno; else "${SYSTEMROOT//\\//}/System32/tar.exe" -xf "$package" -C dist/work/inno; fi
MSYS2_ARG_CONV_EXCL='*' dist/work/inno/tools/ISCC.exe /Qp "/DAppVersion=$version" "/DNumericVersion=${version%%-*}" "$(cygpath -w packaging/windows/iptv-dvr.iss)"
echo "dist/iptv-dvr-$version-win-x64-setup.exe"
