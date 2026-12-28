"""P-SS14 release checks and optional public server launcher. Python 3.11+."""
import argparse
from contextlib import contextmanager
import datetime
import http.client
import json
import os
from pathlib import Path
import re
import socket
import subprocess as sp
import sys
import tempfile
import time
import tomllib
import urllib.request
import zipfile

ROOT = Path(__file__).resolve().parent
PROFILE = ROOT / "p-robust.public.toml"
DATA = ROOT / "data-public"
LOOPBACK = "127.0.0.1"
ALLOWED = {
    "Assemblies/Content.Client.dll",
    "Assemblies/Content.Shared.dll",
    "Assemblies/Content.Shared.Database.dll",
}


def require(ok, message):
    if not ok:
        raise ValueError(message)


def preflight():
    cfg = tomllib.loads(PROFILE.read_text(encoding="utf-8"))
    require(cfg["auth"]["mode"] == 1 and cfg["auth"]["allowlocal"] is False, "Required auth expected")
    require(cfg["game"]["lobbyenabled"] and not cfg["multideck"]["full_plans"], "Check lobby and full_plans")
    require(cfg["status"]["enabled"] and not cfg["net"]["upnp"], "Check status and UPnP")
    require(cfg["build"]["fork_id"] == "p-robust-ss14", "Wrong fork_id")
    require(1 <= cfg["net"]["port"] <= 65535, "Invalid port")
    if cfg["hub"]["advertise"]:
        print("WARNING: hub advertising enabled in profile. Verify URL, tags, contact and hub rules.")
    for name in ("Robust.Server.dll", "Robust.Server.deps.json", "Resources/Assemblies/Content.Server.dll"):
        require((ROOT / name).is_file(), f"Missing {name}")
    runtimes = sp.check_output(["dotnet", "--list-runtimes"], text=True, errors="replace")
    require("Microsoft.NETCore.App 10." in runtimes, "Install .NET 10 Runtime x64")
    with zipfile.ZipFile(ROOT / "Content.Client.zip") as client:
        paths = [entry.filename for entry in client.infolist() if not entry.is_dir()]
        binaries = {s for s in paths if s.lower().endswith((".dll", ".exe", ".so", ".dylib"))}
        require(binaries == ALLOWED, f"Unexpected set of binaries {binaries ^ ALLOWED}")
        require(len(paths) == len(set(paths)) and client.testzip() is None, "Damaged client archive")
        shared = (ROOT / "Resources/Assemblies/Content.Shared.dll").read_bytes()
        require(client.read("Assemblies/Content.Shared.dll") == shared, "Client/server shared code mismatch")
    print(f"PASS package, {len(paths)} files. Port {cfg['net']['port']}, advertise={cfg['hub']['advertise']}", flush=True)
    return cfg, sorted(paths)


def command(data):
    return ["dotnet", "Robust.Server.dll", "--config-file", str(PROFILE), "--data-dir", str(data)]


def fetch(port, path, timeout=60):
    conn = http.client.HTTPConnection(LOOPBACK, port, timeout=timeout)
    try:
        conn.request("GET", path, headers={"Accept-Encoding": "identity"})
        response = conn.getresponse()
        require(response.status == 200, f"{path} returned {response.status}")
        return response.read()
    finally:
        conn.close()


def probe(cfg, paths, catalog):
    with socket.socket() as tcp, socket.socket(type=socket.SOCK_DGRAM) as udp:
        tcp.bind((LOOPBACK, 0))
        port = tcp.getsockname()[1]
        udp.bind((LOOPBACK, port))
    with tempfile.TemporaryDirectory(prefix="p-ss14-") as work:
        args = command(Path(work))
        for value in ("hub.advertise=false", "net.upnp=false", f"net.port={port}",
                      f"net.bindto={LOOPBACK}", f"status.bind={LOOPBACK}:{port}"):
            args.extend(["--cvar", value])
        with tempfile.TemporaryFile() as log:
            server = sp.Popen(args, cwd=ROOT, stdin=sp.PIPE, stdout=log, stderr=sp.STDOUT)
            try:
                deadline = time.monotonic() + 180
                while time.monotonic() < deadline and server.poll() is None:
                    try:
                        status = json.loads(fetch(port, "/status", 4))
                        if status.get("name") == cfg["game"]["hostname"]:
                            break
                    except (OSError, http.client.HTTPException):
                        pass
                    time.sleep(.5)
                else:
                    raise RuntimeError("Server did not start on loopback")
                info = json.loads(fetch(port, "/info"))
                build = info["build"]
                require(info["auth"]["mode"] == "Required", "Authentication is not required")
                require(build["acz"] and build["fork_id"] == cfg["build"]["fork_id"], "Wrong client build")
                version = build["engine_version"]
                entries = fetch(port, "/manifest.txt").decode("utf-8-sig").splitlines()
                require(sorted(row.split(" ", 1)[-1] for row in entries[1:] if row) == paths,
                        "Manifest differs from Content.Client.zip")
                if catalog:
                    url = "https://robust-builds.cdn.spacestation14.com/manifest.json"
                    with urllib.request.urlopen(url, timeout=40) as response:
                        release = json.load(response)[version]
                    require(not release.get("insecure"), f"Update client engine {version}")
                    print(f"PASS engine {version} in official catalog, not marked insecure")
                print(f"PASS loopback {port}, Required auth, ACZ, engine {version}, {len(paths)} paths")
            finally:
                if server.poll() is None:
                    try:
                        server.stdin.write(b"shutdown\n")
                        server.stdin.flush()
                        server.wait(timeout=45)
                    except (OSError, sp.TimeoutExpired):
                        server.kill()
                        server.wait()
                server.stdin.close()
                log.seek(0)
                startup = re.sub(rb"\x1b\[[\d;]*[a-zA-Z]", b"", log.read())
                if server.returncode or re.search(rb"^\[(?:ERRO|FATL|FATAL|ERR |ERROR)", startup, re.M):
                    raise RuntimeError(f"Server check failed, exit {server.returncode}. Inspect server logs.")
            require(b"-> Ready" in startup, "Server did not reach Ready")
            print("PASS clean shutdown")


@contextmanager
def exclusive():
    # Held by the OS until the launcher exits. No stale PID files after a crash.
    with (ROOT / ".p-ss14-host.lock").open("a+b") as lock:
        try:
            if os.name == "nt":
                import msvcrt
                lock.seek(0)
                msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError as exc:
            raise RuntimeError("Could not lock this instance. Stop the server before backup.") from exc
        yield


def backup():
    require(DATA.is_dir(), "No data-public directory yet")
    folder = ROOT / "backups"
    folder.mkdir(exist_ok=True)
    stamp = datetime.datetime.now(datetime.timezone.utc).strftime("%Y%m%d-%H%M%S-%fZ")
    name = folder / f"p-ss14-{stamp}.zip"
    files = [PROFILE, *(p for p in DATA.rglob("*") if p.is_file())]
    with tempfile.NamedTemporaryFile(dir=folder, suffix=".partial", delete=False) as handle:
        temp = Path(handle.name)
    try:
        with zipfile.ZipFile(temp, "w", compression=zipfile.ZIP_DEFLATED) as out:
            for path in files:
                require(path.resolve().is_relative_to(ROOT), f"Path leaves release directory: {path}")
                out.write(path, path.relative_to(ROOT).as_posix())
        with zipfile.ZipFile(temp) as check:
            require(len(check.namelist()) == len(files) and check.testzip() is None, "Backup verification failed")
        require(not name.exists(), "Backup already exists")
        temp.rename(name)
    finally:
        temp.unlink(missing_ok=True)
    print("Verified backup", name)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["check", "probe", "run", "backup"])
    parser.add_argument("--catalog", action="store_true", help="Probe engine version against the SS14 catalog")
    parser.add_argument("--supervise", action="store_true", help="Restart up to three times on failure")
    args = parser.parse_args()
    if args.catalog and args.action != "probe":
        parser.error("--catalog requires probe")
    if args.supervise and args.action != "run":
        parser.error("--supervise requires run")
    if args.action == "backup":
        with exclusive():
            backup()
        return 0
    cfg, paths = preflight()
    os.environ.setdefault("P_DECK_RUST", "on")
    if args.action == "probe":
        probe(cfg, paths, args.catalog)
    elif args.action == "run":
        with exclusive():
            DATA.mkdir(exist_ok=True)
            print("Starting public profile on", cfg["net"]["bindto"], "with data at", DATA, flush=True)
            for attempt in range(4):
                if attempt:
                    delay = 5 * 2 ** (attempt - 1)
                    print(f"Restart {attempt}/3 after {delay}s", flush=True)
                    time.sleep(delay)
                result = sp.call(command(DATA), cwd=ROOT)
                if result == 0 or not args.supervise:
                    return result
            return result
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, RuntimeError, ValueError, KeyError, zipfile.BadZipFile, sp.SubprocessError) as error:
        sys.exit(f"FAIL {error}")
