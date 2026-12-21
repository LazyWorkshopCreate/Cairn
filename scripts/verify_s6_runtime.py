"""Exercise a published Cairn server and its embedded PostgreSQL 18 on Linux."""

import argparse
import contextlib
import fcntl
import http.client
import json
import os
from pathlib import Path
import re
import secrets
import socket
import stat
import subprocess
import unittest
import tempfile
import time
from urllib.parse import urlencode

DEFAULT_PORT = 18760
PGTOOLS = Path("/usr/lib/postgresql/18/bin")
from package_skill import PLATFORMS
from test_packaging_scripts import AssetTests

PG_TOOL_NAMES = ("postgres", "initdb", "pg_ctl", "pg_dump", "pg_restore", "pg_isready", "psql")


def environment(data):
    config = {"PATH": "/usr/bin:/bin", "LANG": "C.UTF-8", "HOME": os.environ["HOME"]}
    return config | {"CAIRN_DATA_DIR": str(data), "CAIRN_DB_MODE": "Embedded"}


def request(port, method, path, expected, body=None, token=None, headers=None):
    connection = http.client.HTTPConnection("127.0.0.1", port, timeout=3)
    try:
        values = dict(headers or {})
        if token:
            values["Authorization"] = f"Bearer {token}"
        connection.request(method, path, body, values)
        response = connection.getresponse()
        data = response.read()
        assert response.status == expected, f"{method} {path}: {response.status} != {expected}"
        return data
    finally:
        connection.close()


def local(binary, data, *args, extra=None):
    result = subprocess.run([binary, *args], env=environment(data) | (extra or {}),
                            capture_output=True, check=True, timeout=60)
    return result.stdout


@contextlib.contextmanager
def launch(binary, data, env=None):
    data.parent.mkdir(parents=True, exist_ok=True)
    log = data.parent / f"{data.name}.log"
    with log.open("wb") as output:
        process = subprocess.Popen([binary], env=env or environment(data), stdout=output, stderr=output)
        try:
            yield process, log
        finally:
            if process.poll() is None:
                process.terminate()
            try:
                process.wait(timeout=90)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()
                raise
            if process.returncode:
                raise RuntimeError(f"Cairn exited with {process.returncode}\n{log.read_text()[-4000:]}")
            assert not (data / "pgdata/postmaster.pid").exists()
            assert not (data / "pgsock").exists()
            assert not (data / "cairn-server.sock").exists()
            assert not (data / "cairn-server.sock.path").exists()


def control_socket(data):
    direct = data / "cairn-server.sock"
    pointer = data / "cairn-server.sock.path"
    return Path(pointer.read_text().strip()) if pointer.exists() else direct


def settings_version(data):
    file = data / "server.json"
    if file.exists():
        return file.stat().st_ino, file.stat().st_mtime_ns
    return None


def wait_for(condition, process, message, delay=0.05):
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        if process.poll() is not None:
            break
        result = condition()
        if result is not None:
            return result
        time.sleep(delay)
    raise RuntimeError(message)


def ready(process, data, previous):
    def check():
        if settings_version(data) in (None, previous) or not control_socket(data).is_socket():
            return None
        candidate = json.loads((data / "server.json").read_text())
        port = candidate["port"]
        try:
            request(port, "GET", "/health/live", 200)
            responding = json.loads(request(port, "GET", "/v1/auth/config", 200))
        except (ConnectionError, TimeoutError):
            return None
        persisted = json.loads((data / "server.json").read_text())
        assert candidate == persisted
        assert responding["instanceId"] == persisted["instanceId"]
        assert responding["canonicalOrigin"] == f"http://127.0.0.1:{persisted['port']}"
        return persisted

    return wait_for(check, process, f"{data} never persisted a ready listener")


@contextlib.contextmanager
def server(binary, data, env=None):
    previous = settings_version(data)
    with launch(binary, data, env) as (process, _):
        yield ready(process, data, previous)


@contextlib.contextmanager
def occupy(port):
    with socket.socket() as occupied:
        occupied.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        occupied.bind(("127.0.0.1", port))
        occupied.listen()
        yield


def grant(binary, data, port, client):
    code = json.loads(local(binary, data, "pair", client))["code"]
    payload = urlencode({"grant_type": "urn:cairn:params:oauth:grant-type:pairing_code",
                         "client_id": f"cairn-{client}", "pairing_code": code,
                         "scope": "cairn.read cairn.write offline_access"})
    headers = {"Content-Type": "application/x-www-form-urlencoded"}
    response = request(port, "POST", "/connect/token", 200, payload, headers=headers)
    request(port, "POST", "/connect/token", 400, payload, headers=headers)
    return json.loads(response)["access_token"]


def sql(data, query):
    return subprocess.check_output([PGTOOLS / "psql", "-X", "-q", "-v", "ON_ERROR_STOP=1", "-h", data / "pgsock",
                                    "-U", "cairn", "-d", "cairn", "-Atc", query],
                                   text=True, timeout=10).strip()


def verify(binary, non18, packages, old_libpq):
    suite = unittest.defaultTestLoader.loadTestsFromTestCase(AssetTests)
    if not unittest.TextTestRunner(verbosity=1).run(suite).wasSuccessful():
        raise RuntimeError("Strict release-asset positive or negative checks failed")
    with tempfile.TemporaryDirectory(prefix="cairn-s6-runtime-") as scratch:
        root = Path(scratch)
        verify_concurrent(binary, root)
        verify_postmaster_recovery(binary, root / "orphan")
        verify_external(binary, root, non18)
        source = root / "source"
        restored = root / "restored"
        archive = root / "cairn-snapshot"
        passphrase = {"CAIRN_S6_PASSPHRASE": secrets.token_hex(32)}
        with occupy(DEFAULT_PORT):
            pinned = subprocess.run([binary], env=environment(root / "pinned") | {"CAIRN_PORT": str(DEFAULT_PORT)},
                                    capture_output=True, timeout=10)
            assert pinned.returncode and b"already in use" in pinned.stderr
            with server(binary, source) as instance:
                port = instance["port"]
                assert DEFAULT_PORT < port <= DEFAULT_PORT + 49
                assert stat.S_IMODE((source / "pgsock").stat().st_mode) == 0o700
                assert stat.S_IMODE((source / "pgdata").stat().st_mode) == 0o700
                assert len(os.fsencode(source / "pgsock" / ".s.PGSQL.5432")) < 90
                assert sql(source, "SHOW listen_addresses") == ""
                assert sql(source, "SHOW TimeZone") == "Asia/Shanghai"
                assert sql(source, "SHOW server_encoding") == "UTF8"
                assert sql(source, "SELECT datlocprovider, datcollate, datctype FROM pg_database WHERE datname='cairn'") == "c|C|C"
                assert sql(source, "SELECT similarity('Cairn','Cairn')") == "1"
                assert sql(source, "SELECT task_date_trunc_shanghai('day', '2026-01-01T17:00:00Z')::date") == "2026-01-02"
                assert json.loads(request(port, "GET", "/v1/auth/config", 200))["instanceId"] == instance["instanceId"]
                desktop = grant(binary, source, port, "desktop")
                cli = grant(binary, source, port, "cli")
                request(port, "GET", "/v1/auth/me", 200, token=desktop)
                workspace = json.loads(request(port, "GET", "/v1/workspaces", 200, token=cli))["defaultWorkspaceId"]
                files = f"/v1/workspaces/{workspace}/files"
                create = {"If-None-Match": "*", "Content-Type": "text/markdown"}
                initial = b"# Original revision"
                updated = b"# Portable revision"
                note = json.loads(request(port, "PUT", files + "/Portable.md", 201, initial, cli, create))
                content = f"{files}/nodes/{note['id']}/content"
                historical = note["revisionId"]
                history = f"/v1/workspaces/{workspace}/revisions/{historical}/content"
                request(port, "PUT", content, 200, updated, cli, {
                    "Content-Type": "text/markdown", "If-Match": '"' + historical.replace("-", "") + '"'
                })
                csv = b"label,value\ncairn,18\n"
                file = json.loads(request(port, "PUT", files + "/Portable.csv", 201, csv, cli,
                                          create | {"Content-Type": "text/csv"}))["id"]
                attachment = f"{files}/nodes/{file}/content"
                json_header = {"Content-Type": "application/json"}
                site = json.loads(request(port, "POST", "/v1/sites", 201, b'{"title":"Portable Site"}',
                                          cli, json_header))["id"]
                page = b"<html><p>Embedded site release</p></html>"
                request(port, "POST", f"/v1/sites/{site}/releases", 201, page, cli,
                        create | {"Content-Type": "text/html"})
                request(port, "PUT", f"/v1/sites/{site}/visibility", 204, b'{"isPublic":true}', cli, json_header)
                sql(source, """
                    CREATE FUNCTION public.s6_restore_delay(int) RETURNS bool LANGUAGE plpgsql AS
                    'BEGIN RETURN $1 > 0; END';
                    CREATE TABLE public.s6_restore_probe (id int CHECK (public.s6_restore_delay(id)));
                    INSERT INTO public.s6_restore_probe SELECT generate_series(1, 1000);
                    CREATE OR REPLACE FUNCTION public.s6_restore_delay(int) RETURNS bool LANGUAGE plpgsql AS
                    'BEGIN PERFORM pg_sleep(0.04); RETURN $1 > 0; END';
                    """)
                interrupted_archive = root / "interrupted-snapshot"
                local(binary, source, "backup", str(interrupted_archive))
                sql(source, "DROP TABLE public.s6_restore_probe; DROP FUNCTION public.s6_restore_delay(int);")
                local(binary, source, "backup", str(archive), "--passphrase-env", "CAIRN_S6_PASSPHRASE", extra=passphrase)
                assert stat.S_IMODE(archive.stat().st_mode) == 0o600
                for platform in PLATFORMS:
                    for suffix in (".zip", ".zip.sha256"):
                        request(port, "GET", f"/downloads/cairn-skill-{platform}{suffix}", 200)
        print(f"PASS cold start, isolated PostgreSQL 18, downloads, CLI/desktop pairing and occupied/pinned port ({port})")

        with server(binary, source) as restarted:
            assert restarted == instance
            assert request(port, "GET", content, 200, token=cli) == b"# Portable revision"
        print("PASS SIGTERM drains PostgreSQL, restart retains instance identity and the confirmed port")

        with occupy(port):
            with server(binary, source) as migrated:
                assert migrated["port"] != port
                assert migrated["instanceId"] == instance["instanceId"]
        with server(binary, source) as migrated_restart:
            assert migrated_restart == migrated
        print("PASS restart migrates an occupied saved port, persists it and retains the instance ID")

        verify_interrupted_restore(binary, root / "interrupted", interrupted_archive)

        local(binary, restored, "restore", str(archive), "--passphrase-env", "CAIRN_S6_PASSPHRASE",
              "--revoke-all-sessions", extra=passphrase)
        assert not (restored / "pgdata" / "postmaster.pid").exists()
        with server(binary, restored) as copied:
            assert copied == instance
            request(port, "GET", "/v1/workspaces", 401, token=cli)
            request(port, "GET", "/v1/workspaces", 401, token=desktop)
            replacement = grant(binary, restored, port, "cli")
            assert request(port, "GET", content, 200, token=replacement) == updated
            assert request(port, "GET", history, 200, token=replacement) == initial
            assert request(port, "GET", attachment, 200, token=replacement) == csv
            assert b"Embedded site release" in request(port, "GET", f"/s/{site}/", 200)
        print("PASS encrypted embedded backup, empty-directory restore, revisions, attachment, site release and revocation")

        for index, package in enumerate(packages):
            target = root / f"package-{index}"
            target.mkdir()
            if package.suffix == ".deb":
                subprocess.run(["dpkg-deb", "-x", package, target], check=True)
                installed = target / "opt/cairn/server"
            else:
                subprocess.run(["tar", "-xzf", package, "-C", target], check=True)
                installed = target / "cairn-server"
            data = root / f"package-data-{index}"
            env = environment(data) | {"HOME": str(target), "LD_LIBRARY_PATH": str(old_libpq)} | passphrase
            verify_private_libpq(installed, old_libpq, env)
            local(installed / "cairn-server", data, "restore", str(archive), "--passphrase-env", "CAIRN_S6_PASSPHRASE",
                  "--revoke-all-sessions", extra=env)
            with server(installed / "cairn-server", data, env) as packaged:
                active = packaged["port"]
                request(active, "GET", "/v1/workspaces", 401, token=cli)
                authorization = grant(installed / "cairn-server", data, active, "cli")
                assert request(active, "GET", content, 200, token=authorization) == updated
            print(f"PASS {package.name}: private libpq, all shipped PG tools and encrypted revoke-all restore")


        long_directory = root / ("long-" * 18) / "data"
        runtime = root / "r"
        runtime.mkdir(mode=0o700)
        with server(binary, long_directory, environment(long_directory) | {"TMPDIR": str(runtime)}) as long_path:
            pointer = long_directory / "cairn-server.sock.path"
            assert stat.S_IMODE(pointer.stat().st_mode) == 0o600
            ipc = control_socket(long_directory)
            assert ipc.is_socket() and ipc.parent.parent == runtime
            assert stat.S_IMODE(ipc.parent.stat().st_mode) == 0o700
            pid = (long_directory / "pgdata/postmaster.pid").read_text().splitlines()
            short_socket = Path(pid[4])
            assert long_path["port"] == DEFAULT_PORT
            assert short_socket.parent == runtime and short_socket.name.startswith("cairn-pg-")
            assert stat.S_IMODE(short_socket.stat().st_mode) == 0o700
            grant(binary, long_directory, DEFAULT_PORT, "cli")
        assert not short_socket.exists() and not ipc.parent.exists()
        print("PASS default listener, short PostgreSQL socket and local control with a long data path")


def verify_postmaster_recovery(binary, data):
    with server(binary, data) as original:
        pass
    cluster = data / "pgdata"
    pidfile = cluster / "postmaster.pid"
    with subprocess.Popen(["sleep", "60"]) as unrelated:
        try:
            pidfile.write_text(f"{unrelated.pid}\n{cluster}\n{int(time.time())}\n5432\n{data / 'pgsock'}\n")
            rejected = subprocess.run([binary], env=environment(data), capture_output=True, timeout=15)
            assert rejected.returncode and b"Cannot verify embedded PostgreSQL process identity" in rejected.stderr
            assert unrelated.poll() is None
        finally:
            unrelated.terminate()
            pidfile.unlink(missing_ok=True)
    # Simulate a surviving postmaster without killing the test runner's parent processes.
    socket_dir = data / "pgsock"
    socket_dir.mkdir(mode=0o700)
    with subprocess.Popen([PGTOOLS / "postgres", "-D", cluster, "-h", "", "-k", socket_dir],
                          stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) as orphan:
        try:
            wait_for(lambda: pidfile.exists() and "ready" in pidfile.read_text(), orphan,
                     "Orphan PostgreSQL fixture failed to start")
            with server(binary, data) as restarted:
                assert restarted == original
                assert orphan.wait(timeout=5) == 0
                assert int(pidfile.read_text().splitlines()[0]) != orphan.pid
        finally:
            if orphan.poll() is None:
                orphan.terminate()
    print("PASS stale PID rejected without signaling another process and verified postmaster recovered")


def verify_concurrent(binary, root):
    paths = [root / "first" / "data", root / "second" / "data"]
    with contextlib.ExitStack() as concurrent:
        processes = [concurrent.enter_context(launch(binary, data))[0] for data in paths]
        states = [ready(process, data, None) for process, data in zip(processes, paths, strict=True)]
        assert states[0]["port"] != states[1]["port"]
        assert states[0]["instanceId"] != states[1]["instanceId"]
    with contextlib.ExitStack() as concurrent:
        restarted = [concurrent.enter_context(server(binary, data)) for data in paths]
        assert restarted == states
    print("PASS concurrent cold starts bind distinct ports and both restart with matching live and persisted settings")


@contextlib.contextmanager
def external_database(tools, directory):
    directory.mkdir()
    cluster = directory / "pgdata"
    for args in (
        [tools / "initdb", "-D", cluster, "-A", "trust", "-U", "cairn", "--no-locale", "-E", "UTF8"],
        [tools / "pg_ctl", "-D", cluster, "-l", directory / "postgres.log", "-o",
         f"-h '' -k {directory}", "-w", "start"],
    ):
        subprocess.run(args, capture_output=True, check=True, timeout=30)
    try:
        yield directory
    finally:
        subprocess.run([tools / "pg_ctl", "-D", cluster, "-m", "fast", "-w", "stop"],
                       capture_output=True, check=True, timeout=30)


def verify_external(binary, root, non18):
    def external_env(data, host):
        return environment(data) | {"CAIRN_DB_MODE": "External",
                                    "ConnectionStrings__Main": f"Host={host};Database=postgres;Username=cairn"}

    def query(host, script):
        return subprocess.check_output([PGTOOLS / "psql", "-X", "-h", host, "-U", "cairn", "-d", "postgres",
                                        "-Atc", script], text=True, timeout=5).strip()

    with external_database(non18, root / "old-pg") as host:
        env = external_env(root / "unsupported", host)
        for args in ([], ["restore", root / "no-such-archive"]):
            rejected = subprocess.run([binary, *args], env=env, capture_output=True, timeout=20)
            assert rejected.returncode and b"External PostgreSQL must be major version 18" in rejected.stderr, rejected.stderr
        assert not query(host, "SELECT tablename FROM pg_tables WHERE schemaname='public'")
        assert not query(host, "SELECT extname FROM pg_extension WHERE extname='pg_trgm'")
    print("PASS actual non-18 PostgreSQL rejected before migration or restore writes")

    with external_database(PGTOOLS, root / "pg18") as host:
        assert not query(host, "SELECT extname FROM pg_extension WHERE extname='pg_trgm'")
        for name, xdg in (("default", {}), ("xdg", {"XDG_DATA_HOME": str(root / "custom-xdg")})):
            home = root / name
            parent = Path(xdg["XDG_DATA_HOME"]) if xdg else home / ".local/share"
            legacy = parent / "Cairn"
            env = external_env(legacy, host) | {"HOME": str(home)} | xdg
            with server(binary, legacy, env) as original:
                old_port = original["port"]
                token = grant(binary, legacy, old_port, "cli")
                workspace = json.loads(request(old_port, "GET", "/v1/workspaces", 200, token=token))["defaultWorkspaceId"]
                sample = b"# Existing install"
                files = f"/v1/workspaces/{workspace}/files"
                note = json.loads(request(old_port, "PUT", f"{files}/{name}.md", 201, sample, token,
                                          {"If-None-Match": "*", "Content-Type": "text/markdown"}))
            assert query(host, "SELECT extname FROM pg_extension WHERE extname='pg_trgm'") == "pg_trgm"
            previous = {str(path.relative_to(legacy)): path.read_bytes()
                        for member in ("keys", "blobs") for path in (legacy / member).rglob("*") if path.is_file()}
            assert any(path.startswith("keys/") for path in previous)
            assert any(path.startswith("blobs/") for path in previous)
            env.pop("CAIRN_DATA_DIR")
            with server(binary, legacy, env) as upgrade:
                assert upgrade == original
                assert request(old_port, "GET", f"{files}/nodes/{note['id']}/content", 200, token=token) == sample
                assert all((legacy / path).read_bytes() == value for path, value in previous.items())
            assert not (parent / "cairn").exists()
    print("PASS empty PG 18 preflight, default and custom XDG upgrades preserve keys, blobs and existing database identity")


def verify_interrupted_restore(binary, data, archive):
    process = subprocess.Popen([binary, "restore", archive, "--revoke-all-sessions"], env=environment(data),
                               stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    marker = data / ".restore-in-progress"
    def restoring():
        if not marker.exists():
            return None
        query = """SELECT pid FROM pg_stat_activity WHERE state='active'
                   AND query LIKE 'COPY public.s6_restore_probe %'"""
        return sql(data, query) or None

    try:
        wait_for(restoring, process, "Restore did not reach the active COPY transaction")
        pid = int((data / "pgdata/postmaster.pid").read_text().splitlines()[0])
        process.terminate()
        _, errors = process.communicate(timeout=30)
        assert process.returncode == 1 and b"The maintenance command was interrupted" in errors, errors
        assert marker.is_file()
        assert not (data / "pgdata/postmaster.pid").exists()
        assert not (data / "pgsock").exists()
        assert not Path(f"/proc/{pid}").exists()
        with (data / ".cairn.lock").open("r+b") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        blocked = subprocess.run([binary], env=environment(data), capture_output=True, timeout=10)
        assert blocked.returncode and b"An interrupted restore requires recovery" in blocked.stderr
        assert not (data / "pgdata/postmaster.pid").exists()
    finally:
        if process.poll() is None:
            process.terminate()
            process.communicate(timeout=90)
    print("PASS SIGTERM during active real PostgreSQL restore stops the child, releases locks and blocks blind startup")


def verify_private_libpq(installed, old_libpq, env):
    postgres = installed / "postgres"
    library = postgres / "lib/libpq.so.5"
    assert library.is_file()
    restricted = env | {"LD_LIBRARY_PATH": f"{postgres / 'lib'}:{old_libpq}"}
    linked = set()
    for name in PG_TOOL_NAMES:
        tool = postgres / "bin" / name
        output = subprocess.check_output([tool, "--version"], env=restricted, text=True, timeout=10)
        assert re.search(r"\(PostgreSQL\) 18\.", output), output
        resolved = subprocess.check_output(["ldd", tool], env=restricted, text=True, timeout=10)
        if "libpq.so.5 =>" in resolved:
            linked.add(name)
            assert f"libpq.so.5 => {library} " in resolved, resolved
    assert {"psql", "pg_dump", "pg_restore", "pg_isready"} <= linked
    shadowed = subprocess.check_output(["ldd", postgres / "bin/psql"], env=env, text=True, timeout=10)
    assert f"libpq.so.5 => {old_libpq / 'libpq.so.5'} " in shadowed, shadowed


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("binary", type=Path)
    parser.add_argument("--non18-bin", type=Path, required=True, help="bin directory of a real non-18 PostgreSQL")
    parser.add_argument("--tarball", type=Path, required=True)
    parser.add_argument("--deb", type=Path, required=True)
    parser.add_argument("--old-libpq", type=Path, required=True, help="directory containing target system's older libpq.so.5")
    args = parser.parse_args()
    verify(args.binary.resolve(), args.non18_bin.resolve(), [args.tarball.resolve(), args.deb.resolve()],
           args.old_libpq.resolve())
