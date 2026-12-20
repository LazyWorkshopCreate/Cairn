#!/usr/bin/env bash
set -euo pipefail

directory="${1:?Specify release assets directory}"
version="${2:?Specify release version}"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[A-Za-z0-9.-]+)?$ ]]
cd -- "$directory"

expected=(
  "cairn-desktop-linux-arm64.deb"
  "cairn-desktop-linux-x64.deb"
  "cairn-desktop-macos-arm64.dmg"
  "cairn-desktop-macos-x64.dmg"
  "cairn-desktop-windows-x64.exe"
  "cairn-macos-arm64.pkg"
  "cairn-macos-x64.pkg"
  "cairn-server_${version}_amd64.deb"
  "cairn-server_${version}_amd64.tar.gz"
  "cairn-server_${version}_arm64.deb"
  "cairn-server_${version}_arm64.tar.gz"
  "cairn-skill-linux-x64.zip"
  "cairn-skill-macos-arm64.zip"
  "cairn-skill-macos-x64.zip"
  "cairn-skill-windows-x64.zip"
)

for asset in "${expected[@]}"; do
  if [[ ! -f "$asset" || ! -s "$asset" || -L "$asset" ]]; then
    printf 'Missing or invalid release asset: %s\n' "$asset" >&2
    exit 1
  fi
done

shopt -s nullglob dotglob
for asset in *; do
  [[ "$asset" == SHA256SUMS && -f "$asset" && ! -L "$asset" ]] && continue
  match=false
  for name in "${expected[@]}"; do
    if [[ "$asset" == "$name" ]]; then match=true; break; fi
  done
  if [[ "$match" == false ]]; then
    printf 'Unexpected release asset: %s\n' "$asset" >&2
    exit 1
  fi
done

sha256sum -- "${expected[@]}" > SHA256SUMS
sha256sum --check SHA256SUMS
