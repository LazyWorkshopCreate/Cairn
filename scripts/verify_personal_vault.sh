#!/usr/bin/env bash
# Build web/dist and viewer/dist, then dotnet publish src/Cairn.Server -c Release -o "$app".
# With PG18, Playwright (optionally PLAYWRIGHT_MODULE) and Chromium installed, run
# bash scripts/verify_personal_vault.sh "$app" [--mobile | --baseline | --absolute].
# No option runs desktop grant and recovery. --mobile repeats that workflow at 390px.
# --baseline runs both workbench layouts including idle lock. --absolute takes 15 minutes.
# Linux, util-linux, iproute2. Re-enter with original uid/gid after enabling
# loopback in a private network namespace. No external network interfaces.
set -eu
exec unshare -Urn sh -ec '
  ip link set lo up
  # Chromium treats loopback alone as offline. This dummy has no peer or gateway.
  ip link add isolated0 type dummy
  ip addr add 192.0.2.1/32 dev isolated0
  ip link set isolated0 up
  uid=$1 gid=$2
  shift 2
  exec unshare -U --map-user="$uid" --map-group="$gid" "$@"
' sh "$(id -u)" "$(id -g)" python3 -B "$(dirname "$0")/verify_personal_vault.py" "$@"
