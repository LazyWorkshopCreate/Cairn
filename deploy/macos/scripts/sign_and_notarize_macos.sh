#!/usr/bin/env bash
set -euo pipefail

repo=$(cd "$(dirname "$0")/.." && pwd)

sign_tree() {
    local root=$1 identity=$2 runtime=${3:-true} item
    local sign_args=()
    find "$root" -exec touch -h {} + 2>/dev/null || true
    if [[ "$runtime" = true ]]; then
        sign_args=(--options runtime --timestamp)
    else
        sign_args=(--timestamp=none)
    fi
    while IFS= read -r -d '' item; do
        if file -b "$item" | grep -q 'Mach-O'; then
            local options=()
            if [[ "$item" == "$root/cairn-server" ]]; then
                options=(--entitlements "$repo/dotnet-entitlements.plist")
            fi
            if [[ "$runtime" = false ]]; then
                codesign --remove-signature "$item" >/dev/null 2>&1 || true
            fi
            codesign --force --sign "$identity" ${sign_args[@]+"${sign_args[@]}"} ${options[@]+"${options[@]}"} "$item"
        fi
    done < <(find "$root" -type f -print0)
    while IFS= read -r -d '' item; do
        if [[ "$runtime" = false ]]; then
            codesign --remove-signature "$item" >/dev/null 2>&1 || true
        fi
        codesign --force --sign "$identity" ${sign_args[@]+"${sign_args[@]}"} "$item"
        codesign --verify --deep --strict "$item"
    done < <(find "$root" -depth -type d \( -name '*.app' -o -name '*.framework' -o -name '*.xpc' \) -print0)
}

notarize() {
    local submission=$1 artifact=$2
    : "${CAIRN_NOTARY_PROFILE:?Set the notarytool Keychain profile}"
    local keychain=()
    if [[ -n "${CAIRN_NOTARY_KEYCHAIN:-}" ]]; then keychain=(--keychain "$CAIRN_NOTARY_KEYCHAIN"); fi
    xcrun notarytool submit "$submission" --keychain-profile "$CAIRN_NOTARY_PROFILE" ${keychain[@]+"${keychain[@]}"} --wait
    xcrun stapler staple "$artifact"
    xcrun stapler validate "$artifact"
}

case "${1:-}" in
    adhoc)
        sign_tree "${2:?Specify a server directory or Cairn.app}" "-" false
        ;;
    tree)
        : "${CAIRN_APP_SIGN_IDENTITY:?Set the Developer ID Application signing identity}"
        sign_tree "${2:?Specify a server directory}" "$CAIRN_APP_SIGN_IDENTITY"
        ;;
    app)
        : "${CAIRN_APP_SIGN_IDENTITY:?Set the Developer ID Application signing identity}"
        app=${2:?Specify Cairn.app}
        sign_tree "$app" "$CAIRN_APP_SIGN_IDENTITY"
        stage=$(mktemp -d)
        trap 'rm -rf -- "$stage"' EXIT
        ditto -c -k --keepParent "$app" "$stage/Cairn.app.zip"
        notarize "$stage/Cairn.app.zip" "$app"
        ;;
    staple)
        : "${CAIRN_APP_SIGN_IDENTITY:?Set the Developer ID Application signing identity}"
        artifact=${2:?Specify the signed package or disk image}
        if [[ "$artifact" = *.dmg ]]; then
            codesign --force --sign "$CAIRN_APP_SIGN_IDENTITY" --timestamp "$artifact"
        fi
        notarize "$artifact" "$artifact"
        ;;
    *) echo "Usage: $0 adhoc DIRECTORY | tree DIRECTORY | app Cairn.app | staple ARTIFACT" >&2; exit 2 ;;
esac
