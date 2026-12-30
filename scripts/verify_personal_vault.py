"""Run with bash scripts/verify_personal_vault.sh PUBLISH_DIR [--absolute | --baseline | --mobile]."""
import argparse
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile

from verify_s6_runtime import PGTOOLS, external_database, server
from verify_vault import environment


def browse(binary, env, phase, evidence, mode, payload=b""):
    print(phase, env["CAIRN_DATA_DIR"], "127.0.0.1", env["CAIRN_PORT"], flush=True)
    with server(binary, Path(env["CAIRN_DATA_DIR"]), env) as instance:
        assert instance["port"] == int(env["CAIRN_PORT"])
        # Transfer the synthetic fixture across the offline restore only in memory.
        reader, writer = socket.socketpair()
        with reader, writer:
            subprocess.run(["node", Path(__file__).with_suffix(".mjs"), binary, phase, evidence, mode],
                           input=payload, env=env | {"FIXTURE_FD": str(writer.fileno())},
                           pass_fds=(writer.fileno(),), check=True, timeout=1000)
            writer.close()
            return reader.makefile("rb").read()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("publish", type=Path)
    choice = parser.add_mutually_exclusive_group()
    choice.add_argument("--absolute", action="store_true", help="15-minute hard deadline with regular searches")
    choice.add_argument("--baseline", action="store_true", help="desktop and mobile CRUD, notes, sharing and idle lock")
    choice.add_argument("--mobile", action="store_true", help="run grant and recovery on touch viewport")
    args = parser.parse_args()
    if {name for _, name in socket.if_nameindex()} != {"lo", "isolated0"}:
        raise SystemExit("Use verify_personal_vault.sh for network isolation")
    if args.baseline:
        subprocess.run(["python3", "-B", Path(__file__).with_name("verify_vault.py"), args.publish], check=True)
        return
    mode = "mobile" if args.mobile else "desktop"
    binary = args.publish.resolve() / "cairn-server"
    os.umask(0o077)
    with tempfile.TemporaryDirectory(prefix="cairn-pv-", dir="/tmp") as path:
        root = Path(path)
        with external_database(PGTOOLS, root / "pg") as host:
            env = environment(root, host)
            if args.absolute:
                browse(binary, env, "absolute", root, mode)
                return
            evidence = tempfile.mkdtemp(prefix="cairn-pv-evidence-", dir=Path.home())
            print("Masked screenshots", evidence, flush=True)
            password = secrets.token_hex(32).encode()
            payload = browse(binary, env, "source", evidence, mode, password)
        # Separate cluster, data directory, HOME, key slot and listener.
        target = root / "target"
        target.mkdir()
        with external_database(PGTOOLS, target / "pg") as host:
            env = environment(target, host)
            print("Offline recovery into empty PG cluster", host, flush=True)
            subprocess.run([binary, "restore", root / "archive", "--vault", "--revoke-all-sessions",
                            "--passphrase-stdin", "--recovery-file", root / "recovery",
                            "--new-recovery-file", target / "rotated"],
                           input=password + b"\n", env=env, capture_output=True, check=True, timeout=120)
            browse(binary, env, "restored", evidence, mode, payload)


if __name__ == "__main__":
    try:
        main()
        print("PASS temporary services and data removed")
    except Exception as error:
        import traceback
        print([(Path(f.filename).name, f.lineno) for f in traceback.extract_tb(error.__traceback__)])
        raise SystemExit(f"Verification failed ({type(error).__name__})") from None
