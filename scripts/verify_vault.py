"""Linux: build web and viewer, dotnet publish src/Cairn.Server -c Release -o /tmp/.../app,
then python3 -B scripts/verify_vault.py /tmp/.../app. Requires PG18, util-linux script,
Playwright (PLAYWRIGHT_MODULE may point to index.mjs) and headless Chromium.
"""
import argparse
from concurrent.futures import ThreadPoolExecutor
import os
from pathlib import Path
import shutil
import socket
import subprocess
import tempfile

from verify_s6_runtime import PGTOOLS, external_database, server


def environment(root, host):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    env = {
        "PATH": os.environ["PATH"], "HOME": str(root), "TMPDIR": str(root), "LANG": "C.UTF-8",
        "DOTNET_ROOT": str(Path(shutil.which("dotnet")).resolve().parent),
        "CAIRN_DATA_DIR": str(root / "data"), "CAIRN_PORT": str(port), "CAIRN_DB_MODE": "External",
        "ConnectionStrings__Main": f"Host={host};Database=postgres;Username=cairn",
        "PLAYWRIGHT_BROWSERS_PATH": os.getenv("PLAYWRIGHT_BROWSERS_PATH", str(Path.home() / ".cache/ms-playwright")),
    }
    for key in ("PLAYWRIGHT_MODULE", "LD_LIBRARY_PATH"):
        if key in os.environ:
            env[key] = os.environ[key]
    return env


def check(binary, mode, evidence):
    with tempfile.TemporaryDirectory(prefix="cairn-vault-test-", dir="/tmp") as path:
        root = Path(path)
        with external_database(PGTOOLS, root / "pg") as host:
            env = environment(root, host)
            port = int(env["CAIRN_PORT"])
            print(f"{mode} private PG socket {host}, server 127.0.0.1:{port}", flush=True)
            with server(binary, root / "data", env) as instance:
                assert instance["port"] == port
                subprocess.run(["node", Path(__file__).with_name("verify_vault_browser.mjs"),
                                binary, mode, evidence], env=env, check=True, timeout=480)
    print(f"{mode} server, PG and temporary data removed", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("publish", type=Path)
    args = parser.parse_args()
    os.umask(0o077)
    screenshots = tempfile.mkdtemp(prefix="cairn-vault-evidence-", dir=Path.home())
    print("Masked screenshots", screenshots, flush=True)
    print(subprocess.check_output([PGTOOLS / "postgres", "--version"], text=True).strip())
    try:
        with ThreadPoolExecutor(max_workers=2) as pool:
            runs = [pool.submit(check, args.publish.resolve() / "cairn-server", device, screenshots)
                    for device in ("desktop", "mobile")]
            for run in runs:
                run.result()
    except Exception as error:
        # Never relay process logs, browser arguments or server diagnostics.
        raise SystemExit(f"Vault verification failed ({type(error).__name__})") from None
