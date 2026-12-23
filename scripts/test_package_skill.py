"""Verification tests for scripts/package_skill.py modular references packaging."""

import argparse
import hashlib
import json
import platform
import struct
import subprocess
import sys
import tempfile
import tomllib
import zipfile
from pathlib import Path

from package_skill import (
    CAIRN_ACCESS_POLICY,
    MACHO_CPU_TYPES,
    MACHO_MAGIC_64,
    matching_access_policy,
    verify_macho_arch,
)

ROOT = Path(__file__).resolve().parents[1]
SKILL = ROOT / "skills" / "cairn"
SCRIPT = ROOT / "scripts" / "package_skill.py"


def detect_host_platform() -> tuple[str, str]:
    key = (platform.system(), platform.machine().lower())
    mapping = {
        ("Windows", "amd64"): ("windows-x64", "cairn.exe"),
        ("Linux", "x86_64"): ("linux-x64", "cairn"),
        ("Darwin", "arm64"): ("macos-arm64", "cairn"),
        ("Darwin", "x86_64"): ("macos-x64", "cairn"),
    }
    return mapping[key]


def assert_macho_validation(tmp: Path) -> None:
    arm64_bin = tmp / "macho-arm64"
    x64_bin = tmp / "macho-x64"
    fat_bin = tmp / "macho-fat"
    elf_bin = tmp / "elf-bin"
    short_bin = tmp / "short-bin"

    arm64_bin.write_bytes(struct.pack("<II", MACHO_MAGIC_64, MACHO_CPU_TYPES["macos-arm64"][0]) + b"\x00" * 16)
    x64_bin.write_bytes(struct.pack("<II", MACHO_MAGIC_64, MACHO_CPU_TYPES["macos-x64"][0]) + b"\x00" * 16)
    fat_bin.write_bytes(struct.pack("<II", 0xBEBAFECA, 2) + b"\x00" * 16)
    elf_bin.write_bytes(b"\x7fELF\x02\x01\x01\x00" + b"\x00" * 16)
    short_bin.write_bytes(b"\xcf\xfa\xed\xfe")

    verify_macho_arch(arm64_bin, "macos-arm64")
    verify_macho_arch(x64_bin, "macos-x64")

    for bad_binary, target_platform, expected in (
        (arm64_bin, "macos-x64", "Mach-O CPU type mismatch"),
        (x64_bin, "macos-arm64", "Mach-O CPU type mismatch"),
        (fat_bin, "macos-arm64", "Expected 64-bit little-endian Mach-O"),
        (elf_bin, "macos-arm64", "Expected 64-bit little-endian Mach-O"),
        (short_bin, "macos-arm64", "too small"),
        (arm64_bin, "linux-x64", "Unsupported Mach-O target platform"),
    ):
        try:
            verify_macho_arch(bad_binary, target_platform)
        except ValueError as exc:
            assert expected in str(exc), f"Expected {expected!r} in {exc!r}"
        else:
            raise AssertionError(f"verify_macho_arch unexpectedly accepted {bad_binary.name} for {target_platform}")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--platform")
    parser.add_argument("--binary", type=Path)
    parser.add_argument("--allow-cross", action="store_true")
    args = parser.parse_args()

    host_plat, host_binary_name = detect_host_platform()
    plat = args.platform or host_plat
    binary_name = "cairn.exe" if plat == "windows-x64" else "cairn"
    is_cross = plat != host_plat
    version = tomllib.loads((ROOT / "cli" / "Cargo.toml").read_text(encoding="utf-8"))["package"]["version"]
    expected_refs = sorted(p.name for p in (SKILL / "references").glob("*.md"))
    assert expected_refs == [
        "01-documents-revisions-discussions.md",
        "02-tasks-and-workload.md",
        "03-releases-analytics-templates.md",
        "04-sites-and-sharing.md",
        "05-workflows-and-settings.md",
        "06-agent-dev-workflow.md",
    ]
    skill = (SKILL / "SKILL.md").read_bytes()
    policy = CAIRN_ACCESS_POLICY.read_bytes()
    assert matching_access_policy(skill, policy)
    assert not matching_access_policy(skill + b"\n", policy)
    assert not matching_access_policy(skill.replace(b"\n", b"\r\n"), policy)

    if args.binary is not None:
        cli_bin = args.binary
    else:
        cli_bin = ROOT / "cli" / "target" / "release" / binary_name
        if not cli_bin.is_file():
            cli_bin = ROOT / "cli" / "target" / "debug" / binary_name
    assert cli_bin.is_file(), f"Build CLI first so {cli_bin} exists"

    commit = "a" * 40
    extra_cross = ["--allow-cross"] if args.allow_cross else []
    with tempfile.TemporaryDirectory() as tmp:
        tmp_path = Path(tmp)
        assert_macho_validation(tmp_path)

        out1 = tmp_path / "skill-1.zip"
        out2 = tmp_path / "skill-2.zip"
        for out in (out1, out2):
            subprocess.check_call(
                [sys.executable, str(SCRIPT), "--platform", plat, "--binary", str(cli_bin),
                 "--output", str(out), "--commit", commit, *extra_cross]
            )

        b1, b2 = out1.read_bytes(), out2.read_bytes()
        assert b1 == b2, "Skill ZIP output must be byte-for-byte deterministic"

        sha_file = out1.with_name(f"{out1.name}.sha256").read_text(encoding="ascii").strip()
        assert sha_file == f"{hashlib.sha256(b1).hexdigest()}  {out1.name}"

        with zipfile.ZipFile(out1, "r") as zf:
            names = zf.namelist()
            assert "cairn/SKILL.md" in names
            assert "cairn/API.md" in names
            assert "cairn/manifest.json" in names
            assert f"cairn/assets/{binary_name}" in names
            assert zf.read("cairn/SKILL.md") == skill
            binary_entry = f"cairn/assets/{binary_name}"
            assert zf.getinfo(binary_entry).external_attr >> 16 == 0o755
            assert zf.read(binary_entry) == cli_bin.read_bytes()
            for ref in expected_refs:
                entry = f"cairn/references/{ref}"
                assert entry in names, f"Missing {entry} in ZIP"
                assert zf.read(entry) == (SKILL / "references" / ref).read_bytes()

            manifest = json.loads(zf.read("cairn/manifest.json").decode("utf-8"))
            assert manifest["name"] == "cairn"
            assert manifest["cliSha256"] == hashlib.sha256(cli_bin.read_bytes()).hexdigest()
            assert manifest["version"] == version
            assert manifest["platform"] == plat
            assert manifest["commit"] == commit
            assert manifest["references"] == [f"references/{r}" for r in expected_refs]

        invalid: list[tuple[str, Path, str, list[str], str]] = [
            (plat, out1, commit, extra_cross, "Expected CLI binary"),
            (plat, cli_bin, "short", extra_cross, "full Git SHA"),
        ]
        if is_cross:
            invalid.append((plat, cli_bin, commit, [], "does not match build host"))
            if plat in MACHO_CPU_TYPES:
                wrong_plat = "macos-x64" if plat == "macos-arm64" else "macos-arm64"
                wrong_dir = tmp_path / "wrong-arch"
                wrong_dir.mkdir()
                wrong_bin = wrong_dir / binary_name
                wrong_bin.write_bytes(
                    struct.pack("<II", MACHO_MAGIC_64, MACHO_CPU_TYPES[wrong_plat][0]) + b"\x00" * 16
                )
                invalid.append((plat, wrong_bin, commit, ["--allow-cross"], "Mach-O CPU type mismatch"))
        else:
            # A Windows native binary also fails the correct filename check for a foreign platform.
            if plat != "windows-x64":
                other_plat = next(name for name in ("linux-x64", "macos-x64") if name != plat)
                invalid.append((other_plat, cli_bin, commit, [], "does not match build host"))
            if platform.system() != "Darwin":
                dummy_dir = tmp_path / "dummy-darwin"
                dummy_dir.mkdir()
                dummy_cairn = dummy_dir / "cairn"
                dummy_cairn.write_bytes(
                    struct.pack("<II", MACHO_MAGIC_64, MACHO_CPU_TYPES["macos-arm64"][0]) + b"\x00" * 16
                )
                invalid.append(
                    ("macos-arm64", dummy_cairn, commit, ["--allow-cross"], "is only supported on macOS build hosts")
                )
        for target, binary, revision, extra_args, message in invalid:
            result = subprocess.run(
                [sys.executable, str(SCRIPT), "--platform", target, "--binary", str(binary),
                 "--output", str(tmp_path / "bad.zip"), "--commit", revision, *extra_args],
                capture_output=True, text=True, check=False,
            )
            assert result.returncode == 2 and message in result.stderr, result.stderr

    if not is_cross:
        for command in (
            ["agent-rules", "templates", "--help"],
            ["auth", "login", "--help"],
            ["auth", "pair", "--help"],
            ["shares", "create", "--help"],
            ["sites", "links", "--help"],
        ):
            subprocess.run([str(cli_bin), *command], check=True, capture_output=True)

    mode = "cross" if is_cross else "native"
    print(f"OK: package_skill.py verified ({plat}, {mode}, v{version}, {len(expected_refs)} reference modules, deterministic ZIP)")


if __name__ == "__main__":
    main()
