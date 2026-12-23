#!/usr/bin/env bash
set -euo pipefail

target_arch=""
if [[ "${1:-}" == "--arch" ]]; then
    target_arch=${2:?Specify target architecture (arm64 or x86_64)}
    shift 2
fi
prefix=${1:?Specify a destination PostgreSQL prefix}
[[ "$prefix" = /* ]]
host_arch=$(uname -m)
if [[ -z "$target_arch" ]]; then
    target_arch=$host_arch
fi
case "$target_arch" in
    arm64|x86_64) ;;
    *)
        echo "Unsupported macOS architecture: $target_arch (expected arm64 or x86_64)" >&2
        exit 2
        ;;
esac
arch_triplet() {
    case "$1" in
        arm64) echo "aarch64-apple-darwin" ;;
        x86_64) echo "x86_64-apple-darwin" ;;
        *) echo "Unsupported macOS architecture: $1" >&2; exit 2 ;;
    esac
}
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
if [[ "$target_arch" == "$host_arch" ]]; then
    LDFLAGS="-Wl,-headerpad_max_install_names" ./configure --prefix="$prefix" --without-icu --without-readline
else
    host_triplet=$(arch_triplet "$host_arch")
    target_triplet=$(arch_triplet "$target_arch")
    sdk=$(xcrun --show-sdk-path)
    CC="clang -arch $target_arch" \
    CPP="clang -arch $target_arch -E" \
    CFLAGS="-O2 -arch $target_arch" \
    LDFLAGS="-arch $target_arch -Wl,-headerpad_max_install_names" \
    PG_SYSROOT="$sdk" \
    ZIC="/usr/sbin/zic" \
    ac_cv_file__dev_urandom=yes \
        ./configure --prefix="$prefix" --without-icu --without-readline --build="$host_triplet" --host="$target_triplet"
fi
make -j"$(sysctl -n hw.ncpu)"
make install
make -C contrib/pg_trgm install

# PostgreSQL relocates its data files by itself. Mach-O dependencies need loader-relative paths.
while IFS= read -r -d '' binary; do
    if ! file -b "$binary" | grep -q 'Mach-O'; then continue; fi
    actual_arch=$(lipo -archs "$binary")
    if [[ "$actual_arch" != "$target_arch" ]]; then
        echo "Expected $target_arch Mach-O binary at $binary, got: $actual_arch" >&2
        exit 1
    fi
    if [[ "$binary" = *.dylib ]]; then
        install_name_tool -id "@rpath/${binary##*/}" "$binary"
    fi
    while IFS= read -r dependency; do
        if [[ "$dependency" != "$prefix/"* ]]; then continue; fi
        relative=$(python3 -c 'import os,sys; print(os.path.relpath(sys.argv[1], os.path.dirname(sys.argv[2])))' "$dependency" "$binary")
        install_name_tool -change "$dependency" "@loader_path/$relative" "$binary"
    done < <(otool -L "$binary" | sed -n '2,$ { s/^[[:space:]]*//; s/ (compatibility version.*$//; p; }')
done < <(find "$prefix/bin" "$prefix/lib" -type f -print0)

test -x "$prefix/bin/postgres"
test -x "$prefix/bin/initdb"
find "$prefix/lib" -type f \( -name 'pg_trgm.so' -o -name 'pg_trgm.dylib' \) | grep -q .
find "$prefix/share" -type f -path '*/timezone/Asia/Shanghai' | grep -q .
