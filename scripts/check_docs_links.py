#!/usr/bin/env python3
"""Validate local Markdown links across the repository.

Scans README.md, README.zh-CN.md, CONTRIBUTING.md, AGENTS.md, docs/, deploy/, desktop/, cli/, skills/ and landing/.
Fenced code blocks and inline code spans are skipped, as are external
(http/https/mailto) and pure-anchor targets. Exits 1 when a local link
does not resolve to an existing file or directory.

Supported link forms (explicit scope): inline Markdown links and images on a
single line — ``[text](dest)`` / ``![alt](dest)`` — with an optional
``<dest>`` angle-bracket wrapper and an optional ``"title"``/``'title'``.
A ``#fragment`` and ``?query`` suffix is stripped before resolution.
Reference-style definitions (``[id]: dest``), links split across multiple
lines, and raw HTML ``<a href=...>``/``<img src=...>`` are NOT parsed and are
therefore outside this gate's coverage.
"""

from __future__ import annotations

import argparse
import re
import sys
from pathlib import Path
from urllib.parse import unquote

ROOT = Path(__file__).resolve().parent.parent

SCAN_ROOTS = ["README.md", "README.zh-CN.md", "CONTRIBUTING.md", "AGENTS.md", "docs", "deploy", "desktop", "cli", "skills", "landing"]
SKIP_DIR_NAMES = {".git", "node_modules", "bin", "obj", "target", "dist"}
ARCHIVE_PREFIXES = ("docs/archive", "deploy/archive")

LINK_RE = re.compile(
    r"!?\[[^\]]*\]\(\s*(<[^>]+>|[^)\s]+)(?:\s+[\"'][^\"']*[\"'])?\s*\)"
)
FENCE_RE = re.compile(r"^\s*(\x60{3,}|~{3,})(.*)$")
INLINE_CODE_RE = re.compile(r"\x60[^\x60]*\x60")


def strip_inline_code(line: str) -> str:
    previous = None
    while previous != line:
        previous = line
        line = INLINE_CODE_RE.sub("", line)
    return line


def is_archive(rel: str) -> bool:
    return any(rel == prefix or rel.startswith(prefix + "/") for prefix in ARCHIVE_PREFIXES)


def iter_markdown_files(include_archive: bool):
    for entry in SCAN_ROOTS:
        base = ROOT / entry
        if base.is_file():
            yield base
            continue
        if not base.is_dir():
            continue
        for path in sorted(base.rglob("*.md")):
            rel = path.relative_to(ROOT).as_posix()
            if any(part in SKIP_DIR_NAMES for part in path.relative_to(ROOT).parts):
                continue
            if not include_archive and is_archive(rel):
                continue
            yield path


def iter_links(path: Path):
    fence_char = ""
    fence_len = 0
    with path.open("r", encoding="utf-8", errors="replace") as handle:
        for lineno, raw in enumerate(handle, start=1):
            line = raw.rstrip("\n")
            fence = FENCE_RE.match(line)
            if fence:
                marker = fence.group(1)
                if not fence_char:
                    fence_char = marker[0]
                    fence_len = len(marker)
                elif marker[0] == fence_char and len(marker) >= fence_len:
                    fence_char = ""
                    fence_len = 0
                continue
            if fence_char:
                continue
            for match in LINK_RE.finditer(strip_inline_code(line)):
                href = match.group(1).strip()
                if href.startswith("<") and href.endswith(">"):
                    href = href[1:-1].strip()
                yield lineno, href


def resolve_target(source: Path, href: str) -> Path:
    target = href.split("#", 1)[0].split("?", 1)[0]
    target = unquote(target)
    if target.startswith("/"):
        return (ROOT / target.lstrip("/")).resolve()
    return (source.parent / target).resolve()


def validate(include_archive: bool) -> int:
    broken = 0
    scanned = 0
    for path in iter_markdown_files(include_archive):
        scanned += 1
        for lineno, href in iter_links(path):
            if not href:
                continue
            lowered = href.lower()
            if lowered.startswith("#") or re.match(r"^[a-z][a-z0-9+.-]*:", lowered):
                continue
            resolved = resolve_target(path, href)
            try:
                parts = resolved.relative_to(ROOT).parts
            except ValueError:
                parts = ()
            if any(part in SKIP_DIR_NAMES for part in parts):
                continue
            if not resolved.exists():
                print(f"{path.relative_to(ROOT).as_posix()}:{lineno} -> {href} ({resolved})")
                broken += 1

    if broken:
        print(f"\n{broken} broken local link(s) across {scanned} file(s).", file=sys.stderr)
        return 1
    print(f"OK: {scanned} file(s) scanned, 0 broken local links.")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Validate local Markdown links.")
    parser.add_argument(
        "--include-archive",
        action="store_true",
        help="also scan docs/archive/ and deploy/archive/",
    )
    args = parser.parse_args()
    return validate(args.include_archive)


if __name__ == "__main__":
    sys.exit(main())
