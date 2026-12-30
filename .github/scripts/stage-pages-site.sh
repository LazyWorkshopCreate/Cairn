#!/usr/bin/env bash
set -euo pipefail

source_dir="${1:?Usage: stage-pages-site.sh <source-dir> <output-dir>}"
output_dir="${2:?Usage: stage-pages-site.sh <source-dir> <output-dir>}"

expected_domain="cairn.lazyworkshop.site"
expected_repo="https://github.com/LazyWorkshopCreate/Cairn"
expected_url="https://${expected_domain}/"

fail() {
  printf 'stage-pages-site: %s\n' "$1" >&2
  exit 1
}

if [[ -L "$source_dir" || ! -d "$source_dir" ]]; then
  fail "Source directory does not exist or is a symlink: $source_dir"
fi

if [[ -e "$output_dir" || -L "$output_dir" ]]; then
  fail "Output path already exists or is a symlink: $output_dir"
fi

required_files=(
  "index.html"
  "styles.css"
  "main.js"
  "architecture.html"
  "architecture.css"
  "architecture.js"
  "404.html"
  "robots.txt"
  "sitemap.xml"
  "CNAME"
)

for file in "${required_files[@]}"; do
  target="$source_dir/$file"
  if [[ -L "$target" || ! -f "$target" || ! -s "$target" ]]; then
    fail "Missing, empty, or symlinked required file: $file"
  fi
done

if LC_ALL=C grep -q $'\r' "$source_dir/CNAME"; then
  fail "CNAME must use LF line endings."
fi

cname_lines="$(wc -l < "$source_dir/CNAME" | tr -d '[:space:]')"
cname_value="$(cat "$source_dir/CNAME")"
if [[ "$cname_lines" -gt 1 || "$cname_value" != "$expected_domain" ]]; then
  fail "CNAME must contain strictly '$expected_domain' with no protocol, path, or whitespace."
fi

for file in "index.html" "main.js" "architecture.html" "architecture.css" "architecture.js" "404.html" "robots.txt" "sitemap.xml"; do
  private_owner='Deron''Qi'
  if grep -qi "$private_owner" "$source_dir/$file"; then
    fail "Private repository identifier found in $file."
  fi
done

if ! grep -Fq "<link rel=\"canonical\" href=\"${expected_url}\">" "$source_dir/index.html"; then
  fail "index.html is missing canonical URL ${expected_url}."
fi
if ! grep -Fq "<meta property=\"og:url\" content=\"${expected_url}\">" "$source_dir/index.html"; then
  fail "index.html is missing og:url ${expected_url}."
fi
if ! grep -Fq "<meta property=\"og:image\" content=\"${expected_url}assets/" "$source_dir/index.html"; then
  fail "index.html is missing og:image under ${expected_url}assets/."
fi
if ! grep -Fq "$expected_repo" "$source_dir/index.html"; then
  fail "index.html is missing public repository URL ${expected_repo}."
fi

for file in "robots.txt" "sitemap.xml"; do
  if ! grep -Fq "$expected_url" "$source_dir/$file"; then
    fail "$file must reference ${expected_url}."
  fi
done

for file in "index.html" "architecture.html" "404.html"; do
  html_file="$source_dir/$file"
  if grep -Eiq '(^|[^[:alnum:]_-])style[[:space:]]*=' "$html_file"; then
    fail "Inline style= attribute is forbidden in $file."
  fi
  while IFS= read -r tag; do
    [[ -z "$tag" ]] && continue
    if ! printf '%s\n' "$tag" | grep -Eiq '[[:space:]]src[[:space:]]*='; then
      fail "Inline <script> tag without src= is forbidden in $file."
    fi
  done < <(tr '\n' ' ' < "$html_file" | grep -Eio '<script[^>]*>' || true)
done

if [[ -L "$source_dir/assets" || ! -d "$source_dir/assets" ]]; then
  fail "assets directory does not exist or is a symlink."
fi

bad_asset="$(find "$source_dir/assets" -mindepth 1 \( -type l -o -name '.*' \) -print -quit)"
if [[ -n "$bad_asset" ]]; then
  fail "assets directory must not contain symlinks or hidden files: $bad_asset"
fi

assets_refs="$(
  grep -hoE '(^|[^/A-Za-z0-9._-])assets/[A-Za-z0-9._/-]+' \
    "$source_dir/index.html" \
    "$source_dir/architecture.html" \
    "$source_dir/404.html" \
    "$source_dir/main.js" \
    "$source_dir/architecture.js" \
    "$source_dir/styles.css" \
    "$source_dir/architecture.css" | sed -E 's/^[^a]*//' | sort -u || true
)"
if [[ -z "$assets_refs" ]]; then
  fail "No asset references found in landing files."
fi

while IFS= read -r ref; do
  [[ -z "$ref" ]] && continue
  case "$ref" in
    *..*) fail "Invalid asset reference path: $ref" ;;
  esac
  target="$source_dir/$ref"
  if [[ -L "$target" || ! -f "$target" || ! -s "$target" ]]; then
    fail "Referenced asset missing, empty, or a symlink: $ref"
  fi
done <<< "$assets_refs"

mkdir -p -- "$output_dir"
for file in "${required_files[@]}"; do
  cp -- "$source_dir/$file" "$output_dir/$file"
done
cp -R -- "$source_dir/assets" "$output_dir/assets"

if [[ -e "$output_dir/README.md" ]]; then
  fail "README.md must not be staged for Pages deployment."
fi

printf 'Staged Pages site at %s for %s\n' "$output_dir" "$expected_domain"
