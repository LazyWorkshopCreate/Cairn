#!/usr/bin/env bash
set -euo pipefail

usage() {
    echo "Usage: $0 --publish DIR --version VERSION --output DIR [--pg-dir POSTGRESQL_18_PREFIX]"
    exit 2
}

publish= version= output= pg_dir=
while (( $# )); do
    (( $# > 1 )) || usage
    case "$1" in
        --publish) publish=$2 ;;
        --version) version=$2 ;;
        --output) output=$2 ;;
        --pg-dir) pg_dir=$2 ;;
        *) usage ;;
    esac
    shift 2
done
[[ -x "$publish/cairn-server" && "$version" =~ ^[0-9][0-9A-Za-z.+~:-]*$ && -n "$output" ]] || usage
[[ -s "$publish/wwwroot/index.html" && -s "$publish/wwwroot/_viewer/pdf/index.html" ]]
for platform in windows-x64 macos-arm64 macos-x64 linux-x64; do
    archive="$publish/downloads/cairn-skill-$platform.zip"
    [[ -s "$archive" && -s "$archive.sha256" ]]
done

repo=$(cd "$(dirname "$0")/.." && pwd)
arch=$(dpkg --print-architecture)
mkdir -p "$output"
output=$(realpath "$output")
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT
bundle="$stage/cairn-server"
mkdir -p "$bundle"
cp -a "$publish/." "$bundle/"
install -m 0644 "$repo"/deploy/systemd/*.service "$bundle/"
depends="adduser, ca-certificates, tzdata, libc6 (>= 2.39), libgcc-s1, libstdc++6, libgssapi-krb5-2, libicu74, libssl3t64, zlib1g"

if [[ -n "$pg_dir" ]]; then
    pg_dir=$(realpath "$pg_dir")
    pg="$pg_dir/bin/pg_config"
    [[ "$("$pg" --version)" =~ ^PostgreSQL\ 18\. ]]
    pg_bin=$("$pg" --bindir)
    pg_lib=$("$pg" --pkglibdir)
    pg_share=$("$pg" --sharedir)
    # Preserve the layout compiled into PostgreSQL, including split distro prefixes.
    runtime="$bundle/postgres/runtime"
    mkdir -p "$runtime$pg_bin" "$runtime$pg_lib" "$runtime$pg_share"
    for tool in postgres initdb pg_ctl pg_dump pg_restore pg_isready psql; do
        install -m 0755 "$pg_dir/bin/$tool" "$runtime$pg_bin/"
    done
    cp -a "$pg_lib/." "$runtime$pg_lib/"
    cp -a "$pg_share/." "$runtime$pg_share/"
    mkdir -p "$bundle/postgres"
    ln -s "runtime$pg_bin" "$bundle/postgres/bin"
    private_lib="$bundle/postgres/lib"
    mkdir -p "$private_lib"
    # Keep a compatible libpq even when the target has an older system copy. Include
    # dependencies that resolve inside the supplied PostgreSQL installation as well.
    for binary in "$runtime$pg_bin"/* "$pg_lib"/*.so; do
        while read -r library path; do
            if [[ "$library" = libpq.so.5 || "$path" = "$pg_dir/"* || "$path" = "$pg_lib/"* ]]; then
                install -m 0644 "$path" "$private_lib/$library"
            fi
        done < <(ldd "$binary" | awk '$2 == "=>" && $3 ~ /^\// {print $1, $3}')
    done
    [[ -s "$private_lib/libpq.so.5" ]]
    for tool in postgres initdb pg_ctl pg_dump pg_restore pg_isready psql; do
        LD_LIBRARY_PATH="$private_lib" "$bundle/postgres/bin/$tool" --version | grep -Eq '\(PostgreSQL\) 18\.'
    done
    [[ -s "$runtime$pg_share/extension/pg_trgm.control" ]]
    depends+=", libldap2, libxml2, libxslt1.1, liblz4-1, libzstd1, libreadline8t64, libpam0g, libsystemd0, libnuma1, liburing2"
else
    depends+=", postgresql-18"
fi

tar -czf "$output/cairn-server_${version}_${arch}.tar.gz" -C "$stage" cairn-server

deb="$stage/deb"
install -d "$deb/DEBIAN" "$deb/opt/cairn" "$deb/usr/bin" "$deb/usr/lib/systemd/system"
mv "$bundle" "$deb/opt/cairn/server"
ln -s /opt/cairn/server/cairn-server "$deb/usr/bin/cairn-server"
install -m 0644 "$repo/deploy/systemd/cairn-server.service" "$deb/usr/lib/systemd/system/"
install -m 0755 "$repo/deploy/linux/postinst" "$repo/deploy/linux/prerm" "$repo/deploy/linux/postrm" "$deb/DEBIAN/"
printf 'Package: cairn-server\nVersion: %s\nArchitecture: %s\nMaintainer: Cairn contributors\nDepends: %s\nDescription: Self-hosted personal knowledge and task workspace\n' \
    "$version" "$arch" "$depends" > "$deb/DEBIAN/control"
"$repo/scripts/package_linux_deb.sh" "$version" "$deb" "$output/cairn-server_${version}_${arch}.deb"
