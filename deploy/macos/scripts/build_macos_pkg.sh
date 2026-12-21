#!/usr/bin/env bash
set -euo pipefail

unsigned=false
if [[ "${1:-}" == "--unsigned" ]]; then
    unsigned=true
    shift
fi
server=${1:?Specify Cairn Server directory}
desktop=${2:?Specify Cairn.app}
version=${3:?Specify the version}
output=${4:?Specify output .pkg}
root=$(cd "$(dirname "$0")/.." && pwd)
if [[ "$unsigned" = false ]]; then
    : "${CAIRN_INSTALLER_SIGN_IDENTITY:?Set the Developer ID Installer signing identity}"
    xcrun stapler validate "$desktop"
fi
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT
mkdir -p "$stage/server" "$stage/desktop"
ditto "$server" "$stage/server"
install -m 0644 "$root/io.cairn.server.plist.template" "$stage/server/"
ditto "$desktop" "$stage/desktop/Cairn.app"
if [[ "$unsigned" = false ]]; then
    xcrun stapler validate "$stage/desktop/Cairn.app"
fi
mkdir -p "$stage/scripts"
install -m 0755 "$root/scripts/preinstall" "$root/scripts/postinstall" "$stage/scripts/"
pkgbuild --root "$stage/server" --identifier io.cairn.server --version "$version" \
    --install-location "/Library/Application Support/Cairn/Server" --scripts "$stage/scripts" "$stage/server.pkg"
pkgbuild --root "$stage/desktop" --identifier io.cairn.desktop --version "$version" \
    --install-location /Applications "$stage/desktop.pkg"
if [[ "$unsigned" = false ]]; then
    productbuild --distribution "$root/distribution.xml" --package-path "$stage" \
        --sign "$CAIRN_INSTALLER_SIGN_IDENTITY" "$output"
    "$root/scripts/sign_and_notarize_macos.sh" staple "$output"
else
    productbuild --distribution "$root/distribution.xml" --package-path "$stage" "$output"
fi
