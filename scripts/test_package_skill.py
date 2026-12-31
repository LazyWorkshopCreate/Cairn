"""Verification tests for scripts/package_skill.py modular references packaging."""

import hashlib
import json
import platform
import subprocess
import sys
import tempfile
import tomllib
import zipfile
from pathlib import Path

from package_skill import CAIRN_ACCESS_POLICY, matching_access_policy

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


def main() -> None:
    plat, binary_name = detect_host_platform()
    version = tomllib.loads((ROOT / "cli" / "Cargo.toml").read_text(encoding="utf-8"))["package"]["version"]
    expected_refs = sorted(p.name for p in (SKILL / "references").glob("*.md"))
    assert expected_refs == [
        "01-documents-revisions-discussions.md",
        "02-tasks-and-workload.md",
        "03-releases-analytics-templates.md",
        "04-sites-and-sharing.md",
        "05-workflows-and-settings.md",
        "06-agent-dev-workflow.md",
        "07-vault.md",
    ]
    skill = (SKILL / "SKILL.md").read_bytes()
    policy = CAIRN_ACCESS_POLICY.read_bytes()
    assert matching_access_policy(skill, policy)
    assert not matching_access_policy(skill + b"\n", policy)
    assert not matching_access_policy(skill.replace(b"\n", b"\r\n"), policy)

    cli_bin = ROOT / "cli" / "target" / "release" / binary_name
    if not cli_bin.is_file():
        cli_bin = ROOT / "cli" / "target" / "debug" / binary_name
    assert cli_bin.is_file(), f"Build CLI first so {cli_bin} exists"

    commit = "a" * 40
    with tempfile.TemporaryDirectory() as tmp:
        out1 = Path(tmp) / "skill-1.zip"
        out2 = Path(tmp) / "skill-2.zip"
        for out in (out1, out2):
            subprocess.check_call(
                [sys.executable, str(SCRIPT), "--platform", plat, "--binary", str(cli_bin), "--output", str(out), "--commit", commit]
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

        invalid = [
            (plat, out1, commit, "Expected CLI binary"),
            (next(name for name in ("linux-x64", "macos-x64") if name != plat), cli_bin, commit, "does not match build host"),
            (plat, cli_bin, "short", "full Git SHA"),
        ]
        # A Windows native binary also fails the correct filename check for a foreign platform.
        if plat == "windows-x64":
            invalid.pop(1)
        for target, binary, revision, message in invalid:
            result = subprocess.run(
                [sys.executable, str(SCRIPT), "--platform", target, "--binary", str(binary),
                 "--output", str(Path(tmp) / "bad.zip"), "--commit", revision],
                capture_output=True, text=True, check=False,
            )
            assert result.returncode == 2 and message in result.stderr, result.stderr

    for command in (
        ["agent-rules", "templates", "--help"],
        ["auth", "login", "--help"],
        ["auth", "pair", "--help"],
        ["shares", "create", "--help"],
        ["sites", "links", "--help"],
    ):
        subprocess.run([str(cli_bin), *command], check=True, capture_output=True)

    print(f"OK: package_skill.py verified ({plat}, v{version}, {len(expected_refs)} reference modules, deterministic ZIP)")


if __name__ == "__main__":
    main()
