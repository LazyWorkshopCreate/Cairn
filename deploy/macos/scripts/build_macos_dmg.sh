#!/usr/bin/env bash
set -euo pipefail

unsigned=false
if [[ "${1:-}" == "--unsigned" ]]; then
    unsigned=true
    shift
fi
desktop=${1:?Specify Cairn.app}
output=${2:?Specify output .dmg}
if [[ "$unsigned" = false ]]; then
    xcrun stapler validate "$desktop"
fi
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT
ditto "$desktop" "$stage/Cairn.app"
if [[ "$unsigned" = false ]]; then
    xcrun stapler validate "$stage/Cairn.app"
fi
ln -s /Applications "$stage/Applications"
hdiutil create -volname Cairn -format UDZO -srcfolder "$stage" "$output"
if [[ "$unsigned" = false ]]; then
    "$(dirname "$0")/sign_and_notarize_macos.sh" staple "$output"
fi
