#!/usr/bin/env bash
set -euo pipefail

prefix=${1:?Specify a destination PostgreSQL prefix}
[[ "$prefix" = /* ]]
version=18.7
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT
cd "$stage"
archive="postgresql-$version.tar.bz2"
url="https://ftp.postgresql.org/pub/source/v$version/$archive"
curl --fail --silent --show-error --location --remote-name "$url"
curl --fail --silent --show-error --location --remote-name "$url.sha256"
shasum -a 256 -c "$archive.sha256"
tar -xf "$archive"
cd "postgresql-$version"
LDFLAGS="-Wl,-headerpad_max_install_names" ./configure --prefix="$prefix" --without-icu --without-readline
make -j"$(sysctl -n hw.ncpu)"
make install
make -C contrib/pg_trgm install

# PostgreSQL relocates its data files by itself. Mach-O dependencies need loader-relative paths.
while IFS= read -r -d '' binary; do
    if ! file -b "$binary" | grep -q 'Mach-O'; then continue; fi
    if [[ "$binary" = *.dylib ]]; then
        install_name_tool -id "@rpath/${binary##*/}" "$binary"
    fi
    while IFS= read -r dependency; do
        if [[ "$dependency" != "$prefix/"* ]]; then continue; fi
        relative=$(python3 -c 'import os,sys; print(os.path.relpath(sys.argv[1], os.path.dirname(sys.argv[2])))' "$dependency" "$binary")
        install_name_tool -change "$dependency" "@loader_path/$relative" "$binary"
    done < <(otool -L "$binary" | sed -n '2,$ { s/^[[:space:]]*//; s/ (compatibility version.*$//; p; }')
done < <(find "$prefix/bin" "$prefix/lib" -type f -print0)
