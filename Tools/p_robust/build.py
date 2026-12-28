"""Build the local Rust server or attach a tested backend to a Hybrid ACZ package."""

import argparse
import io
import json
import os
import shutil
import subprocess
import sys
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
RT = REPO / "RobustToolbox"
NAMES = {"win-x64": "p_deck_sections.dll", "linux-x64": "libp_deck_sections.so"}
CLIENT_DLLS = {
    "Assemblies/Content.Client.dll",
    "Assemblies/Content.Shared.dll",
    "Assemblies/Content.Shared.Database.dll",
}


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def verify_deps(raw):
    deps = json.loads(raw)["libraries"]
    require(
        "YamlDotNet/18.1.2" in deps and "YamlDotNet/18.1.0" not in deps, "Review the server YAML dependency."
    )


def package(archive, output, rid, library):
    startup = "Start-Local.cmd" if rid == "win-x64" else "start-local.sh"
    with zipfile.ZipFile(archive) as base:
        names = set(base.namelist())
        require(
            {"Robust.Server.dll", "Content.Client.zip", "Robust.Server.deps.json"} <= names,
            "Expected a complete Hybrid ACZ distribution.",
        )
        require(not names.intersection(NAMES.values()), "Use the original SS14 server zip as input.")
        require(not names.intersection({startup, "p-robust.local.toml", "p-robust.public.toml", "host.py"}), "Extra startup files in input.")
        raw = base.read("Robust.Server.deps.json")
        require(json.loads(raw)["runtimeTarget"]["name"].endswith("/" + rid), "Platform mismatch.")
        verify_deps(raw)
        with zipfile.ZipFile(io.BytesIO(base.read("Content.Client.zip"))) as client:
            binaries = {s for s in client.namelist() if s.lower().endswith((".dll", ".so", ".exe", ".dylib"))}
            require(binaries == CLIENT_DLLS, f"Unexpected client binaries {binaries ^ CLIENT_DLLS}")
    output.parent.mkdir(exist_ok=True, parents=True)
    with archive.open("rb") as src, output.open("xb") as dest:
        shutil.copyfileobj(src, dest)
    with zipfile.ZipFile(output, "a", compression=zipfile.ZIP_DEFLATED) as out:
        out.write(library, NAMES[rid])
        out.write(HERE / "Start.ru.md", "Start.ru.md")
        out.write(REPO / "LICENSE.TXT", "Notices/SS14/LICENSE.TXT")
        for path in RT.glob("LICENSE*"):
            if path.is_file():
                out.write(path, "Notices/RobustToolbox/" + path.name)
        out.write(REPO / "p-robust.local.toml", "p-robust.local.toml")
        out.write(REPO / "p-robust.public.toml", "p-robust.public.toml")
        out.write(HERE / "host.py", "host.py")
        entry = zipfile.ZipInfo(startup)
        entry.external_attr = 0o100755 << 16
        out.writestr(entry, (HERE / startup).read_bytes().replace(b"\r\n", b"\n"))
    with zipfile.ZipFile(output) as out:
        require(out.testzip() is None, "Damaged server zip.")
    print(output)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    host = "win-x64" if os.name == "nt" else "linux-x64"
    parser.add_argument("--platform", choices=NAMES, default=host)
    parser.add_argument("--library", type=Path, help="Prebuilt native library, for cross-packaging.")
    parser.add_argument("--package", type=Path, help="Existing clean SS14.Server_<RID>.zip from Hybrid ACZ.")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    if args.platform != host and not (args.library and args.package):
        parser.error("Cross-packaging needs --package and --library.")
    if not args.package and (args.library or args.output):
        parser.error("--library and --output apply to packages only.")
    name = NAMES[args.platform]
    lib = args.library
    if lib is None:
        subprocess.run(
            [sys.executable, RT / "Tools/ServerPhysics3D/check.py", "--build-only"], cwd=REPO, check=True
        )
        lib = RT / "Robust.Server/Physics3D/Native/target/release" / name
    require(lib.is_file() and lib.name == name, f"Expected {name}")
    if args.package:
        file = args.output or REPO / "release" / ("P-SS14-V11-" + args.platform + ".zip")
        package(args.package, file, args.platform, lib)
    else:
        subprocess.run(
            [
                "dotnet",
                "build",
                "Content.Server/Content.Server.csproj",
                "-c",
                "Release",
                "-m:3",
                "-p:RobustILLink=false",
                "-v:q",
            ],
            cwd=REPO,
            check=True,
        )
        folder = REPO / "bin/Content.Server"
        verify_deps((folder / "Content.Server.deps.json").read_bytes())
        shutil.copy2(lib, folder / name)
        print("Built", folder, "with", name)
