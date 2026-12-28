import argparse
import datetime
import hashlib
import http.client
import json
import os
import queue
import re
import subprocess as sp
import tempfile
import threading
import time
import urllib.request
import zipfile
from pathlib import Path

if not __debug__:
    raise RuntimeError("Run these assertions without python -O.")
parser = argparse.ArgumentParser(
    description="Test a trusted, unpacked Windows V11 server with the official SS14.Loader over localhost."
)
parser.add_argument("server", type=Path)
parser.add_argument("--out", type=Path)
parser.add_argument("--pilots", type=int, default=1,
                    help="Local signed clients for the station benchmark, subject to RAM and server limits.")
parser.add_argument("--station-ticks", type=int, default=0,
                    help="Run the mixed Saltern test for 120 to 3600 ticks in a fresh local round.")
parser.add_argument(
    "--loader",
    type=Path,
    default=Path(
        os.environ.get(
            "SS14_CHECK_BIN",
            r"C:\Program Files (x86)\Steam\steamapps\common\Space Station 14 Playtest\bin_x64",
        )
    ),
)
args = parser.parse_args()
if not 1 <= args.pilots <= 300 or args.pilots > 1 and not args.station_ticks:
    parser.error("Choose 1..300 local pilots and supply --station-ticks for multiplayer tests.")
if args.station_ticks and not 120 <= args.station_ticks <= 3600:
    parser.error("--station-ticks must be zero or between 120 and 3600")
test = args.server.resolve()
out = args.out.resolve() if args.out else Path(tempfile.mkdtemp(prefix="p-ss14-check-"))
out.mkdir(parents=True, exist_ok=True)
loader = args.loader.resolve()
mode = "on"
assert (loader / "SS14.Loader.exe").is_file() and (loader / "signing_key").is_file()
package = test / "Content.Client.zip"
assert (test / "p_deck_sections.dll").is_file() and package.exists()


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


with urllib.request.urlopen(
    "https://robust-builds.cdn.spacestation14.com/manifest.json", timeout=45
) as response:
    catalog = json.load(response)
from socket import AF_INET, SOCK_DGRAM, SOCK_STREAM, socket

for kind in (SOCK_STREAM, SOCK_DGRAM):
    with socket(AF_INET, kind) as sock:
        sock.bind(("127.0.0.1", 12142))


run = "network-" + mode + "-" + datetime.datetime.now().strftime("%Y%m%d-%H%M%S")
d = out / run
d.mkdir()
(d / "data").mkdir()
log = (d / "server.log").open("w", encoding="utf-8")
f = (d / "check.log").open("w", encoding="utf-8")


def report(*s):
    print(*s, flush=True)
    print(*s, file=f, flush=True)


report("Test directory:", str(d))
p = sp.Popen(
    [
        "dotnet",
        str(test / "Robust.Server.dll"),
        "--config-file",
        str(test / "p-robust.local.toml"),
        "--cvar",
        "hub.advertise=false",
        "--cvar",
        "net.bindto=127.0.0.1",
        "--cvar",
        "status.bind=127.0.0.1:12142",
        "--cvar",
        "admin.admins_count_in_playercount=true",
        "--data-dir",
        str(d / "data"),
    ],
    cwd=test,
    env={**os.environ, "P_DECK_RUST": mode},
    stdin=sp.PIPE,
    stdout=sp.PIPE,
    stderr=sp.STDOUT,
    encoding="utf-8",
    errors="replace",
    creationflags=sp.CREATE_NO_WINDOW,
)
q = queue.Queue()


def read():
    for line in p.stdout:
        line = re.sub(r"\x1b\[[\d;]*[a-zA-Z]", "", line.rstrip())
        log.write(line + "\n")
        log.flush()
        q.put(line)
    q.put(None)


t = threading.Thread(target=read, daemon=True)
t.start()


def wait(pattern, limit=15):
    end = time.monotonic() + limit
    while time.monotonic() < end:
        try:
            s = q.get(timeout=0.5)
        except queue.Empty:
            continue
        if s is None:
            raise RuntimeError("Server exited. See server.log")
        m = re.search(pattern, s, re.IGNORECASE)
        if m:
            report(s)
            return m
    raise TimeoutError(pattern)


def send(text):
    report(">", text)
    p.stdin.write(text + "\n")
    p.stdin.flush()


def status():
    req = http.client.HTTPConnection("127.0.0.1", 12142, timeout=8)
    req.request("GET", "/status")
    resp = req.getresponse()
    assert resp.status == 200, resp.status
    data = json.loads(resp.read())
    (d / "status.json").write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
    report(
        "HTTP",
        resp.status,
        {k: v for k, v in data.items() if k in ("name", "map", "preset", "players", "round_id", "run_level")},
    )
    req.close()
    assert data.get("name") == "SS14 - P-RobustToolbox V11"
    assert data["map"] == "Saltern" and data["run_level"] == 1 and data["preset"] == "Sandbox", data
    return data


client = None
additional = []
try:
    wait(r"Server Version .* -> Ready", 200)
    send("physics3d stats")
    wait("enabled=True maps=", 65)
    send("lsmap")
    mid = wait(r"(\d+): .*init: True, paused: False, nent: \d+, grids: \d+", 30)[1]
    send("lsgrid")
    wait(r"map: " + mid + r", ent: ")
    data = status()
    sockets = sp.check_output(["netstat", "-ano"], text=True, errors="ignore")
    sockets = [l.strip() for l in sockets.splitlines() if re.search(r"^\s*(TCP|UDP)\s+\S+:12142\s", l)]
    report("\n".join(sockets))
    assert sockets and all("127.0.0.1:12142" in l for l in sockets)
    assert any("UDP" in l for l in sockets) and any("LISTEN" in l for l in sockets)

    def cmd(c, rx, timeout=12):
        send("pdeck " + c)
        return wait(rx, timeout)

    def use(pad, uid):
        cmd(f"use {pad} {uid}", "handled=True")

    def put(uid, g, x, y):
        cmd(f"put {uid} {g} {x} {y}", r"Moved \d+")

    def inspect(uid, level):
        cmd("inspect " + uid, rf"level={level} falling=False")

    def deck(level):
        return cmd(f"deckinfo {root} {level}", r"deckgrid=(\d+) revision=(\d+) builds=(\d+) generation=(\d+)")

    def stats():
        return cmd(
            "stats " + root,
            r"levels=(\d+) tiles=(\d+) mass=(\S+) rebuilds=(\d+) openings=(\d+) falls=(\d+) landed=(\d+) drop=(\S+) gasMoles=(\S+) lifts=(\d+) cabinKPa=(\S+)",
        )

    demo = cmd(
        "demo " + mid + " 2400 2400",
        r"base=(\d+) upper=(\d+) up=(\d+) down=(\d+) lift=(\d+) back=(\d+) hatch=(\d+) build=(\d+)",
        25,
    )
    root, upper, up, down, lift, back, hatch, build = demo.groups()
    time.sleep(2.5)
    before = stats()
    assert before[1] == "2" and float(before[11]) > 50, before.groups()

    def fetch(uri):
        h = http.client.HTTPConnection("127.0.0.1", 12142, timeout=100)
        h.request("GET", uri, headers={"Accept-Encoding": "identity"})
        resp = h.getresponse()
        report("GET", uri, resp.status)
        assert resp.status == 200, resp.status
        body = resp.read()
        h.close()
        return body

    info = json.loads(fetch("/info"))
    build_info = info["build"]
    version = build_info["engine_version"]
    report(
        "Build",
        {k: build_info.get(k) for k in ("engine_version", "fork_id", "acz")},
        "Auth",
        info["auth"]["mode"],
    )
    assert (
        build_info["fork_id"] == "p-robust-ss14" and build_info["acz"] and info["auth"]["mode"] == "Required"
    )
    release = catalog[version]
    assert not release.get("insecure")
    entry = release["platforms"]["win-x64"]
    engine = out / ("Robust.Client_win-x64_" + version + ".zip")
    if not engine.exists():
        assert entry["url"].startswith("https://robust-builds.cdn.spacestation14.com/")
        with urllib.request.urlopen(entry["url"], timeout=60) as response:
            engine.write_bytes(response.read())
    assert sha256(engine) == entry["sha256"].upper()
    report("Verified engine SHA256", entry["sha256"], "insecure", release.get("insecure"))
    raw = fetch("/manifest.txt")
    (d / "manifest.txt").write_bytes(raw)
    lines = raw.decode("utf-8-sig").splitlines()
    report("Manifest", lines[0], len(lines) - 1)
    paths = [line.split(" ", 1)[-1] for line in lines[1:] if line]
    dll = sorted(k for k in paths if k.lower().endswith((".dll", ".so", ".dylib", ".exe")))
    report("Assemblies", dll[:10])
    assert [Path(k).name for k in dll] == [
        "Content.Client.dll",
        "Content.Shared.Database.dll",
        "Content.Shared.dll",
    ]
    assert not any(
        re.search("p_deck_sections|BepuPhysics|Robust.Server", path, re.IGNORECASE) for path in paths
    )
    with zipfile.ZipFile(package) as z:
        names = [entry.filename for entry in z.infolist() if not entry.is_dir()]
    report("Diff between zip and manifest", len(set(paths) ^ set(names)))
    assert sorted(names) == sorted(paths)
    with zipfile.ZipFile(package) as z:
        for line in lines[1:]:
            hexdig, name = line.split(" ", 1)
            assert hashlib.blake2b(z.read(name), digest_size=32).hexdigest().upper() == hexdig, name
    report("PASS: hybrid ACZ matches package in paths and file hashes. No server DLLs.")
    assert hashlib.blake2b(raw, digest_size=32).hexdigest().upper() == build_info["manifest_hash"]
    import ctypes as ct
    import struct

    lib = ct.CDLL(
        str(test / "zstd.dll" if (test / "zstd.dll").exists() else test / "runtimes/win-x64/native/zstd.dll")
    )
    decompress = lib.ZSTD_decompress
    decompress.argtypes = [ct.c_void_p, ct.c_size_t, ct.c_char_p, ct.c_size_t]
    decompress.restype = ct.c_size_t
    records = [l.split(" ", 1) for l in lines[1:]]
    h = http.client.HTTPConnection("127.0.0.1", 12142, timeout=60)
    with zipfile.ZipFile(package) as z:
        for start in range(0, len(records), 512):
            batch = records[start : start + 512]
            request = struct.pack(f"<{len(batch)}i", *range(start, start + len(batch)))
            h.request(
                "POST",
                "/download",
                request,
                {
                    "Accept-Encoding": "identity",
                    "Content-Type": "application/octet-stream",
                    "X-Robust-Download-Protocol": "1",
                },
            )
            response = h.getresponse()
            assert response.status == 200, response.status
            (flags,) = struct.unpack("<i", response.read(4))
            assert flags in (0, 1)
            for hexdig, name in batch:
                (size,) = struct.unpack("<i", response.read(4))
                assert z.getinfo(name).file_size == size
                length = struct.unpack("<i", response.read(4))[0] if flags else 0
                assert 0 <= length <= size
                content = response.read(length or size)
                if length:
                    dest = ct.create_string_buffer(size)
                    assert decompress(dest, size, content, length) == size
                    content = dest.raw
                assert hashlib.blake2b(content, digest_size=32).hexdigest().upper() == hexdig, name
            assert not response.read()
    h.close()
    report("PASS: /info manifest hash verified. Downloaded and verified via /download:", len(records))
    cl = (d / "client.log").open("w", encoding="utf-8")
    env = {**{k: v for k, v in os.environ.items() if not k.startswith("SS14_")}, "ALSOFT_DRIVERS": "null"}
    client = sp.Popen(
        [
            str(loader / "SS14.Loader.exe"),
            str(engine),
            entry["sig"],
            str(loader / "signing_key"),
            "--headless",
            "--cvar",
            "res.rsipreloadingenabled=false",
            "--cvar",
            "res.texturepreloadingenabled=false",
            "--launcher",
            "--connect",
            "--connect-address",
            "127.0.0.1:12142",
            "--ss14-address",
            "ss14://127.0.0.1:12142/",
            "--username",
            "DeckPilot",
            "--mount-zip",
            str(package),
        ],
        cwd=d,
        env=env,
        stdin=sp.DEVNULL,
        stdout=cl,
        stderr=sp.STDOUT,
        creationflags=sp.CREATE_NO_WINDOW,
    )
    report("Testing content client, PID", client.pid)
    for i in range(60):
        time.sleep(2)
        assert client.poll() is None, ("client exited", client.returncode)
        if i % 2 == 0 and status()["players"] == 1:
            break
    else:
        raise TimeoutError("Client did not connect")
    for i in range(25):
        if "Runlevel changed to: InGame" in (d / "client.log").read_text(encoding="utf-8", errors="replace"):
            break
        time.sleep(1)
    else:
        report("No debug runlevel line. Checking player entity on server.")
    time.sleep(3)
    actor = cmd("board " + root, r"Boarded (\d+)")[1]
    cmd("save " + root + " occupied", "Disembark players")
    time.sleep(1.5)
    inspect(actor, 1)
    use(up, actor)
    time.sleep(2)
    inspect(actor, 2)
    assert status()["players"] == 1 and client.poll() is None
    put(actor, upper, 0, 1)
    use(hatch, actor)
    time.sleep(1.3)
    assert int(stats()[5]) >= 1
    put(actor, upper, 0, 0)
    time.sleep(2)
    inspect(actor, 1)
    landed = stats()
    assert int(landed[7]) == int(before[7]) + 1 and float(landed[8]) == 3
    report("PASS: player fell through open hatch and landed")
    put(actor, root, -2, 1)
    use(up, actor)
    time.sleep(1.2)
    put(actor, upper, 0, 1)
    use(hatch, actor)
    put(actor, upper, -2, 1)
    use(down, actor)
    time.sleep(1.5)
    inspect(actor, 1)
    assert status()["players"] == 1 and client.poll() is None
    report("PASS: network client remained connected across both deck transfers")
    put(actor, root, 2, 1)
    use(lift, actor)
    time.sleep(2.2)
    assert stats()[10] == "0"
    inspect(actor, 1)
    assert client.poll() is None
    report("PASS: calling lift without selecting a floor did not move the passenger")
    cmd("leave", r"Returned \d+")
    time.sleep(2)
    assert client.poll() is None and status()["players"] == 1
    report("PASS: player returned to original boarding position")
    crew, cargo = cmd("sample " + root, r"crew=(\d+) cargo=(\d+)").groups()
    inspect(crew, 1)
    use(up, crew)
    inspect(crew, 2)
    use(down, crew)
    inspect(crew, 1)
    report("PASS: round trip with humanoid via stair interactions")
    put(crew, root, 2, 1)
    use(lift, crew)
    assert stats()[10] == "1"
    put(crew, root, -2, 1)
    time.sleep(.35)
    assert stats()[10] == "0"
    inspect(crew, 1)
    inspect(cargo, 1)
    report("PASS: departure cancelled as soon as caller left the lift")
    put(crew, root, 2, 1)
    use(lift, crew)
    time.sleep(2.6)
    inspect(crew, 2)
    inspect(cargo, 2)
    report("PASS: lift delivered crew and cargo")
    put(crew, upper, 0, 1)
    use(hatch, crew)
    put(cargo, upper, 0, 0)
    time.sleep(2.5)
    inspect(cargo, 1)
    after = stats()
    assert (
        int(after[7]) == int(landed[7]) + 1
        and float(after[8]) == 3
        and float(after[9]) > 0
        and int(after[2]) + 1 == int(before[2])
    )
    report("PASS: open hatch exchanged gas, cargo landed, hull lost one tile")
    use(hatch, crew)
    time.sleep(0.5)
    closed = stats()
    assert closed[5] == "0" and before[2] == closed[2] and before[3] == closed[3]
    put(crew, upper, 1, 1)
    bottom_plan, top_plan = deck(1), deck(2)
    assert bottom_plan[2] != "0" and deck(2).groups() == top_plan.groups()
    cmd("tile " + upper + " 1 1 empty", "Set empty")
    time.sleep(.3)
    # SS14 may parent a falling entity to the map while its tile is absent.
    cmd("inspect " + crew, r"falling=True .*mobile=False")
    cmd("tile " + upper + " 1 1 floor", "Set floor")
    time.sleep(.55)
    cmd("inspect " + crew, r"level=2 falling=False .*mobile=True")
    assert stats()[7] == after[7]
    report("PASS: closing a hole during a fall restored movement on the source floor")
    assert deck(1)[2] == bottom_plan[2]
    rebuilt = deck(2)
    assert rebuilt[2] != top_plan[2] and int(rebuilt[3]) == int(top_plan[3]) + 1
    report("PASS: only the modified deck rebuilt its plan")
    cmd("tile " + upper + " 1 1 empty", "Set empty")
    time.sleep(2.5)
    inspect(crew, 1)
    assert int(stats()[7]) == int(after[7]) + 1
    cmd("inspect " + crew, r"level=1 falling=False .*mobile=True")
    report("PASS: movement restored after landing")
    cmd("tile " + upper + " 1 1 floor", "Set floor")
    time.sleep(0.5)
    final = stats()
    assert final[2] == before[2] and final[3] == before[3]
    report("PASS: crew fell through a real missing tile, repair restored mass")
    put(crew, upper, -2, 1)
    use(build, crew)
    inspect(crew, 2)
    assert stats()[1] == "3"
    use(build, crew)
    inspect(crew, 3)
    report("PASS: normal stair interaction creates next grid before moving passenger")
    cmd("routes " + root, "Queued 64 routes")
    wait("Demo routes found=64 total=64", 25)
    cmd("vents " + upper + " open", "Vents=8 open=True")
    time.sleep(2.0)
    saved = stats()
    assert saved[1] == "3" and saved[5] == "8"
    cmd("save " + root + " ship7", r"Saved ship7 levels=3", 60)
    cmd("save " + root + " ship7", "Slot exists")
    cmd("save " + root + " ../invalid", "Use a slot name")
    send("physics3d ship " + mid + " 3600 3600 0 48 8 2")
    hull = wait(r"Created (\d+)\.")[1]
    send("physics3d breach " + hull + " 24 4 0 1 4")
    wait("Breach complete. Fragments=2")
    send("physics3d stats")
    wait(r"rust=True sections=[1-9]\d* splits=[1-9]\d* .*airBatches=[1-9]\d*")
    report("PASS: 64 routes, air batches, ship save, two detached fragments")
    impact = cmd("impact " + mid + " 4500 4500", r"Impact test left=(\d+) right=(\d+)", 30)
    time.sleep(2.5)
    for vessel in impact.groups():
        cmd("stats " + vessel, r"contacts=[1-9]\d* upperMass=[1-9]")
    send("physics3d stats")
    wait(r"rust=True .*gasShares=[1-9]\d* paths=[1-9]\d*")
    report("PASS: upper deck collision, native gas exchange and A*")
    if args.station_ticks:
        ticks = args.station_ticks
        # The test connects only to its own server. Each additional process uses
        # the same signed distribution and its own guest name and log.
        memory = (ct.c_ulonglong * 8)()
        memory[0] = ct.sizeof(memory)
        for index in range(2, args.pilots + 1):
            # MEMORYSTATUSEX starts with two DWORDs, then two ULONGLONGs.
            if not ct.windll.kernel32.GlobalMemoryStatusEx(ct.byref(memory)):
                raise ct.WinError()
            if memory[2] < 2 * 1024**3:
                raise RuntimeError(f"Low available memory after {index-1} clients. Stopping this test.")
            pilot = f"DeckPilot{index}"
            options = list(client.args)
            options[options.index("DeckPilot")] = pilot
            path = d / f"client-{index}.log"
            with path.open("w", encoding="utf-8") as sink:
                instance = sp.Popen(options, cwd=d, env=env, stdin=sp.DEVNULL, stdout=sink,
                                    stderr=sp.STDOUT, creationflags=sp.CREATE_NO_WINDOW)
            additional.append((instance, path))
            for _ in range(90):
                time.sleep(2)
                assert instance.poll() is None, (pilot, instance.returncode)
                if "Runlevel changed to: InGame" in path.read_text(encoding="utf-8", errors="replace"):
                    break
            else:
                raise TimeoutError(pilot)
            assert status()["players"] == index
            report("Signed local client in game", index)
        cmd(f"bench {mid} 6 {ticks}", "Station benchmark ships=6 mice=48", 40)
        result = wait(r"Station result ticks=(\d+) .*activeNPC=(\d+) powered=(\d+) activeAir=(\d+) "
                      r"reactions=(\d+) gasShares=(\d+) paths=(\d+)", 90 + ticks / 15)
        assert int(result[1]) == ticks and all(int(v) > 0 for v in result.groups()[1:])
        assert status()["players"] == args.pilots and client.poll() is None
        assert all(proc.poll() is None for proc, _ in additional)
        report("PASS: mixed live station workload with connected clients", args.pilots)
    send("restartroundnow")
    wait("Restarting round!", 20)
    wait("Starting round!", 80)
    send("physics3d stats")
    wait("enabled=True maps=0 bodies=0 active=0", 90)
    send("lsmap")
    new_map = wait(r"(\d+): Saltern, init: True, paused: False, nent: \d+, grids: \d+", 35)[1]
    data2 = status()
    assert data2["round_id"] > data["round_id"]
    report("PASS: next round, clean 3D world")
    root = cmd("load ship7 " + new_map + " 2600 2600", r"Loaded ship7 base=(\d+) levels=3", 60)[1]
    time.sleep(2.5)
    loaded = stats()
    assert loaded.groups()[:3] == saved.groups()[:3] and loaded[5] == saved[5]
    assert float(loaded[9]) > 0 and float(loaded[11]) > 50
    cmd("load ship7 " + new_map + " 2600 2600", "destination is obstructed", 60)
    assert client.poll() is None and status()["players"] == args.pilots
    report("PASS: three decks, openings, gas, tiles and mass restored after round change")
    base, middle, high = deck(1), deck(2), deck(3)
    send("delete " + middle[1])
    wait(rf"Repaired grid={root} removed=1 levels=2 tiles=90\b")
    repaired = stats()
    assert repaired[5] == "0" and deck(1)[2] == base[2] and deck(2)[1] == high[1]
    assert deck(2)[4] != high[4] and deck(2)[2] != middle[2]
    send("delete " + high[1])
    wait(rf"Repaired grid={root} removed=1 levels=1 tiles=81\b")
    assert stats()[1] == "1" and deck(1)[1] == root
    report("PASS: middle and top deletion preserved the base, remapped indices and cleared upper tiles")
    scenario = cmd("demo " + new_map + " 3400 3400", demo.re.pattern, 25)
    root, upper, up, down, lift, back, hatch, build = scenario.groups()
    crew, cargo = cmd("sample " + root, r"crew=(\d+) cargo=(\d+)").groups()
    put(crew, root, 2, 1)
    put(cargo, root, -2, 1)
    use(lift, crew)
    assert stats()[10] == "1"
    put(cargo, root, 2, 0)
    time.sleep(2.5)
    inspect(crew, 2)
    inspect(cargo, 1)
    report("PASS: cargo arriving after departure stayed behind")
    put(crew, root, 2, 1)
    use(lift, crew)
    assert stats()[10] == "1"
    send("delete " + upper)
    wait(rf"Repaired grid={root} removed=1 levels=1 tiles=81\b")
    assert stats()[10] == "0"
    inspect(crew, 1)
    inspect(cargo, 1)
    report("PASS: deleting lift destination cancelled the active trip")
finally:
    if p.poll() is None:
        try:
            send("shutdown")
            p.wait(timeout=45)
        except (BrokenPipeError, sp.TimeoutExpired):
            if p.poll() is None:
                p.terminate()
                p.wait(timeout=10)
    for instance, path in additional:
        if instance.poll() is None:
            try:
                instance.wait(timeout=4)
            except sp.TimeoutExpired:
                instance.terminate()
                instance.wait(timeout=10)
    if client is not None:
        if client.poll() is None:
            try:
                client.wait(timeout=4)
            except sp.TimeoutExpired:
                client.terminate()
                client.wait(timeout=10)
        cl.close()
    t.join(timeout=3)
    report("Server exit:", p.poll())
assert p.returncode == 0
lines = (d / "server.log").read_text(encoding="utf-8").splitlines()
native = [line for line in lines if "[RustDeck]" in line]
report("Native checks:", native)
assert len(native) == 1 and "First section, mode=" + mode in native[0], native
errors = [l for l in lines if re.search(r"^\[(?:ERRO|FATL|FATAL|ERR |ERROR)", l)]
assert not errors, errors[:5]
for _, path in additional:
    other = path.read_text(encoding="utf-8", errors="replace")
    assert "ENABLING sandboxing" in other and "Runlevel changed to: InGame" in other
    assert "Failed to verify engine signature" not in other
    assert not re.search(r"^\[(?:ERRO|FATL|FATAL|ERR |ERROR)", other, re.M), path
    for assembly in ("Content.Shared.Database", "Content.Shared", "Content.Client"):
        assert assembly + ": Verified IL" in other, path
lines = (d / "client.log").read_text(encoding="utf-8", errors="replace").splitlines()
errors = [l for l in lines if re.search(r"^\[(?:ERRO|FATL|FATAL|ERR |ERROR)", l)]
assert not errors, errors[:5]
assert not any("Failed to verify engine signature" in l for l in lines)
assert any("ENABLING sandboxing" in l for l in lines)
assert any("Runlevel changed to: InGame" in l for l in lines)
for assembly in ("Content.Shared.Database", "Content.Shared", "Content.Client"):
    assert any(assembly + ": Verified IL" in l for l in lines)
report("PASS: SS14.Loader, official signed client, local P-RobustToolbox V11 server with Rust")
