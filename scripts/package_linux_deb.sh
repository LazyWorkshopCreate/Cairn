#!/usr/bin/env bash
# Normalize the Debian control version for both the server tree and Tauri archive.
set -euo pipefail
version=${1:?version}
source_path=${2:?package tree or .deb}
output=${3:?destination .deb}
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] || exit 2

# RC1 was shipped literally and sorts above both 0.1.0~rc.2 and 0.1.0.
# All subsequent packages must keep the epoch, including stable releases.
deb_version="$version"
if [[ "$version" != 0.1.0-rc.1 ]]; then
    deb_version="1:${version/-/\~}"
fi
if [[ -f "$source_path" ]]; then
    stage=$(mktemp -d)
    trap 'rm -rf -- "$stage"' EXIT
    dpkg-deb --raw-extract "$source_path" "$stage"
    source_path=$stage
fi
control="$source_path/DEBIAN/control"
grep -Fxq "Version: $version" "$control"
sed -i "s/^Version: .*/Version: $deb_version/" "$control"
dpkg-deb --root-owner-group --build "$source_path" "$output"
test "$(dpkg-deb -f "$output" Version)" = "$deb_version"
