"""Package a platform-specific cairn Skill with its CLI asset."""

import argparse
import hashlib
import json
import platform
import struct
import subprocess
import tomllib
import zipfile
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
SKILL = ROOT / "skills" / "cairn"
CAIRN_ACCESS_POLICY = ROOT / "src" / "Cairn.Server" / "Mcp" / "CairnAccessPolicy.md"
PLATFORMS = {"windows-x64", "macos-arm64", "macos-x64", "linux-x64"}
MACHO_MAGIC_64 = 0xFEEDFACF
MACHO_CPU_TYPES = {
    "macos-arm64": (0x0100000C, "arm64"),
    "macos-x64": (0x01000007, "x86_64"),
}
FIXED_ZIP_TIME = (2020, 1, 1, 0, 0, 0)


REQUIRED_REFERENCES = (
    "01-documents-revisions-discussions.md", "02-tasks-and-workload.md",
    "03-releases-analytics-templates.md", "04-sites-and-sharing.md",
    "05-workflows-and-settings.md", "06-agent-dev-workflow.md",
)


def cli_entry(platform: str) -> str:
    return "cairn/assets/cairn.exe" if platform == "windows-x64" else "cairn/assets/cairn"


def required_entries(platform: str) -> set[str]:
    return {"cairn/SKILL.md", "cairn/API.md", "cairn/manifest.json", cli_entry(platform),
            *(f"cairn/references/{name}" for name in REQUIRED_REFERENCES)}


def matching_access_policy(skill: bytes, policy: bytes) -> bool:
    _, heading, section = skill.partition(b"\n## Cairn Access Rules\n")
    return bool(heading) and section.partition(b"\n## ")[0] == policy


def add_bytes(archive: zipfile.ZipFile, target: str, data: bytes, executable: bool = False) -> None:
    info = zipfile.ZipInfo(target, date_time=FIXED_ZIP_TIME)
    info.create_system = 3
    info.external_attr = (0o755 if executable else 0o644) << 16
    info.compress_type = zipfile.ZIP_DEFLATED
    archive.writestr(info, data)


def verify_macho_arch(binary: Path, target_platform: str, *, run_lipo: bool = False) -> None:
    if target_platform not in MACHO_CPU_TYPES:
        raise ValueError(f"Unsupported Mach-O target platform: {target_platform}")
    expected_cpu, expected_arch = MACHO_CPU_TYPES[target_platform]
    with binary.open("rb") as stream:
        header = stream.read(8)
    if len(header) < 8:
        raise ValueError(f"Binary is too small to be a 64-bit Mach-O file: {binary}")
    magic, cputype = struct.unpack("<II", header)
    if magic != MACHO_MAGIC_64:
        raise ValueError(f"Expected 64-bit little-endian Mach-O binary, got magic 0x{magic:08x}")
    if cputype != expected_cpu:
        raise ValueError(
            f"Mach-O CPU type mismatch for {target_platform}: expected 0x{expected_cpu:08x}, got 0x{cputype:08x}"
        )
    if run_lipo:
        actual_arch = subprocess.check_output(["lipo", "-archs", str(binary)], text=True, timeout=15).strip()
        if actual_arch != expected_arch:
            raise ValueError(f"lipo -archs mismatch for {target_platform}: expected {expected_arch}, got {actual_arch}")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--platform", required=True, choices=sorted(PLATFORMS))
    parser.add_argument("--binary", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--commit", help="Source Git commit; defaults to HEAD")
    parser.add_argument("--allow-cross", action="store_true", help="Allow macOS cross-packaging with Mach-O validation")
    args = parser.parse_args()

    binary = args.binary.absolute()
    expected_name = Path(cli_entry(args.platform)).name
    if binary.name != expected_name or not binary.is_file():
        parser.error(f"Expected CLI binary named {expected_name}")
    if not (SKILL / "SKILL.md").is_file() or not (SKILL / "API.md").is_file():
        parser.error("Skill instructions are incomplete")

    skill_bytes = (SKILL / "SKILL.md").read_bytes()
    if not matching_access_policy(skill_bytes, CAIRN_ACCESS_POLICY.read_bytes()):
        parser.error("The Skill access rules must match the Remote MCP access policy byte-for-byte")

    references_dir = SKILL / "references"
    reference_files: list[tuple[str, bytes]] = []
    if not references_dir.is_dir():
        parser.error("Skill references directory is missing")
    for ref_path in sorted(references_dir.glob("*.md"), key=lambda p: p.name):
        if not ref_path.is_file():
            continue
        raw_bytes = ref_path.read_bytes()
        if not raw_bytes.strip():
            parser.error(f"Reference file is empty: {ref_path.name}")
        try:
            raw_bytes.decode("utf-8")
        except UnicodeDecodeError as exc:
            parser.error(f"Reference file is not valid UTF-8 ({ref_path.name}): {exc}")
        reference_files.append((f"references/{ref_path.name}", raw_bytes))
    if not reference_files:
        parser.error("Skill references directory contains no markdown modules")

    cargo = tomllib.loads((ROOT / "cli" / "Cargo.toml").read_text(encoding="utf-8"))
    host = (platform.system(), platform.machine().lower())
    expected_host = {
        "windows-x64": ("Windows", "amd64"),
        "macos-arm64": ("Darwin", "arm64"),
        "macos-x64": ("Darwin", "x86_64"),
        "linux-x64": ("Linux", "x86_64"),
    }[args.platform]
    version = cargo["package"]["version"]
    if host != expected_host:
        if not args.allow_cross:
            parser.error(f"Package platform {args.platform} does not match build host {host}")
        if host[0] != "Darwin" or args.platform not in MACHO_CPU_TYPES:
            parser.error(
                f"Cross-packaging {args.platform} is only supported on macOS build hosts (current host: {host})"
            )
        try:
            verify_macho_arch(binary, args.platform, run_lipo=True)
        except (OSError, ValueError, subprocess.SubprocessError) as exc:
            parser.error(str(exc))
    else:
        try:
            actual_version = subprocess.check_output([binary, "--version"], text=True, timeout=15).rstrip("\n")
        except (OSError, subprocess.SubprocessError):
            parser.error("Could not run the native CLI to verify its version")
        if actual_version != f"cairn {version}":
            parser.error(f"CLI version mismatch: {actual_version}")
    commit = args.commit or subprocess.check_output(
        ["git", "rev-parse", "HEAD"], cwd=ROOT, text=True
    ).strip()
    if len(commit) != 40 or any(ch not in "0123456789abcdef" for ch in commit.lower()):
        parser.error("Commit must be a full Git SHA")
    binary_bytes = binary.read_bytes()
    manifest = {
        "name": "cairn",
        "version": version,
        "platform": args.platform,
        "commit": commit,
        "cliSha256": hashlib.sha256(binary_bytes).hexdigest(),
        "references": [rel for rel, _ in reference_files],
    }
    entries = [
        ("cairn/SKILL.md", skill_bytes, False),
        ("cairn/API.md", (SKILL / "API.md").read_bytes(), False),
        *[(f"cairn/{rel}", data, False) for rel, data in reference_files],
        (cli_entry(args.platform), binary_bytes, True),
        (
            "cairn/manifest.json",
            (json.dumps(manifest, indent=2, sort_keys=True) + "\n").encode("utf-8"),
            False,
        ),
    ]
    if not required_entries(args.platform).issubset(target for target, data, _ in entries if data.strip()):
        parser.error("Skill package is missing required instructions, references or CLI")
    args.output.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(args.output, "w") as archive:
        for target, data, executable in sorted(entries, key=lambda item: item[0]):
            add_bytes(archive, target, data, executable=executable)

    archive_sha256 = hashlib.sha256(args.output.read_bytes()).hexdigest()
    args.output.with_name(f"{args.output.name}.sha256").write_text(
        f"{archive_sha256}  {args.output.name}\n", encoding="ascii", newline="\n"
    )
    print(f"{args.output}: sha256={archive_sha256}")


if __name__ == "__main__":
    main()
