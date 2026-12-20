"""Validate the inputs of a strict Cairn.Server release build."""

import hashlib
from html.parser import HTMLParser
import json
from pathlib import Path
import re
import sys
from urllib.parse import unquote, urljoin, urlsplit
import zipfile

from package_skill import PLATFORMS, cli_entry, required_entries

CMAP_INVENTORY = Path(__file__).resolve().parents[1] / "viewer/pdfjs-cmaps.txt"
VIEWER_BASE = "/_viewer/pdf/"


def require(path: Path) -> None:
    if not path.is_file() or path.stat().st_size == 0:
        raise ValueError(f"missing or empty release asset: {path}")


def required_file(root: Path, asset: str) -> Path:
    path = root / asset
    if not path.resolve().is_relative_to(root.resolve()):
        raise ValueError(f"invalid asset path {asset!r} for {root}")
    require(path)
    return path


def validate_web(web: Path) -> None:
    manifest = web / ".vite/manifest.json"
    require(manifest)
    entries = json.loads(manifest.read_text(encoding="utf-8"))
    pending = []
    for key, name in (("index.html", "main"), ("src/share/main.ts", "share")):
        entry = entries.get(key, {})
        if not entry.get("isEntry") or entry.get("name") != name:
            raise ValueError(f"{manifest} must contain a valid {name} entry ({key})")
        pending.append(key)
    validate_web_html(web, "index.html", entries["index.html"]["file"])
    for name in ("share.html", "share/index.html"):
        if (web / name).exists():
            validate_web_html(web, name, entries["src/share/main.ts"]["file"])
    visited = set()
    while pending:
        key = pending.pop()
        if key in visited:
            continue
        visited.add(key)
        if key not in entries:
            raise ValueError(f"missing Vite manifest dependency {key!r}")
        entry = entries[key]
        for asset in [entry["file"], *entry.get("css", []), *entry.get("assets", [])]:
            required_file(web, asset)
        pending.extend(entry.get("imports", []))
        pending.extend(entry.get("dynamicImports", []))


class HtmlAssets(HTMLParser):
    def __init__(self):
        super().__init__()
        self.modules = []
        self.references = []

    def handle_starttag(self, tag, attrs):
        attributes = dict(attrs)
        if tag == "script" and attributes.get("src"):
            self.references.append(attributes["src"])
            if (attributes.get("type") or "").lower() == "module":
                self.modules.append(attributes["src"])
        if tag == "link" and attributes.get("href"):
            relations = (attributes.get("rel") or "").lower().split()
            if {"stylesheet", "modulepreload", "icon"}.intersection(relations):
                self.references.append(attributes["href"])


def local_asset(document: str, reference: str) -> str | None:
    target = urlsplit(urljoin(f"/{document}", reference))
    if target.scheme or target.netloc:
        return None
    return unquote(target.path).removeprefix("/")


def validate_web_html(web: Path, document: str, entry: str) -> None:
    index = required_file(web, document)
    parser = HtmlAssets()
    parser.feed(index.read_text(encoding="utf-8"))
    modules = [path for url in parser.modules if (path := local_asset(document, url)) is not None]
    if modules != [entry]:
        raise ValueError(f"{index} local module entries {modules!r} must match manifest entry {entry!r}")
    for url in parser.references:
        if (path := local_asset(document, url)) is not None:
            required_file(web, path)


def validate_viewer(viewer: Path) -> None:
    index = required_file(viewer, "index.html")
    parser = HtmlAssets()
    parser.feed(index.read_text(encoding="utf-8"))
    if not parser.modules:
        raise ValueError(f"missing PDF viewer entry module in {index}")
    workers = set()
    for source in parser.modules:
        if not source.startswith(VIEWER_BASE) or not source.endswith((".js", ".mjs")):
            raise ValueError(f"invalid PDF viewer entry module {source}")
        entry = required_file(viewer, source.removeprefix(VIEWER_BASE))
        workers.update(re.findall(r'["\x27\x60]' + VIEWER_BASE + r'([^"\x27\x60\s]*pdf\.worker[^"\x27\x60\s]*\.mjs)["\x27\x60]',
                                  entry.read_text(encoding="utf-8")))
    if not workers:
        raise ValueError(f"missing PDF viewer worker reference in {viewer}")
    for worker in workers:
        required_file(viewer, worker)

    expected = set(CMAP_INVENTORY.read_text(encoding="utf-8").splitlines())
    if len(expected) != 169 or "LICENSE" not in expected:
        raise ValueError("invalid locked PDF.js CMap inventory")
    cmaps = viewer / "cmaps"
    actual = {path.name for path in cmaps.iterdir()}
    if actual != expected:
        raise ValueError(f"incorrect PDF.js CMap inventory in {cmaps}: missing {sorted(expected - actual)}, "
                         f"unexpected {sorted(actual - expected)}")
    for filename in expected:
        required_file(cmaps, filename)


def validate_skills(skills: Path) -> None:
    for platform in sorted(PLATFORMS):
        archive = skills / f"cairn-skill-{platform}.zip"
        checksum = archive.with_suffix(".zip.sha256")
        require(archive)
        require(checksum)
        with archive.open("rb") as stream:
            digest = hashlib.file_digest(stream, "sha256").hexdigest()
        if checksum.read_text(encoding="ascii").split() != [digest, archive.name]:
            raise ValueError(f"invalid SHA-256 sidecar for {archive}")
        with zipfile.ZipFile(archive) as package:
            for entry in sorted(required_entries(platform)):
                if package.namelist().count(entry) != 1 or not package.getinfo(entry).file_size:
                    raise ValueError(f"missing, duplicate or empty Skill entry {entry} in {archive}")
            metadata = json.loads(package.read("cairn/manifest.json"))
            with package.open(cli_entry(platform)) as command:
                binary_digest = hashlib.file_digest(command, "sha256").hexdigest()
            if metadata.get("platform") != platform or metadata.get("cliSha256") != binary_digest:
                raise ValueError(f"incorrect platform or CLI checksum in {archive}")


def validate(web: Path, viewer: Path, skills: Path) -> None:
    validate_web(web)
    validate_viewer(viewer)
    validate_skills(skills)


if __name__ == "__main__":
    try:
        validate(*map(Path, sys.argv[1:]))
    except (OSError, ValueError, AttributeError, KeyError, zipfile.BadZipFile) as error:
        sys.exit(f"Cairn release assets: {error}")
