"""Build and verify one CS2-ShowTriggers installation ZIP."""

import argparse
import stat
from pathlib import Path
from tempfile import NamedTemporaryFile
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo


ROOT = Path(__file__).resolve().parents[1]
PLUGIN = "CS2-ShowTriggers"
EXTRACTOR = f"{PLUGIN}-ClipExtractor"


def extractor_files(directory, rid):
    windows = rid == "win-x64"
    required = [
        f"{EXTRACTOR}.exe" if windows else EXTRACTOR,
        f"{EXTRACTOR}.dll",
        f"{EXTRACTOR}.deps.json",
        f"{EXTRACTOR}.runtimeconfig.json",
        "ValveResourceFormat.dll",
        "coreclr.dll" if windows else "libcoreclr.so",
    ]
    for name in required:
        path = directory / name
        if not path.is_file() or not path.stat().st_size:
            raise SystemExit(f"Missing or empty file in {rid} publish output: {path}")

    return {
        f"{PLUGIN}/clip-extractor/{path.relative_to(directory).as_posix()}": path
        for path in sorted(directory.rglob("*"))
        if path.is_file() and path.suffix.lower() != ".pdb"
    }


def write_and_verify(archive, files, executable):
    with ZipFile(archive, "w") as package:
        for name, path in files.items():
            info = ZipInfo.from_file(path, name)
            info.create_system = 3  # Preserve Unix modes when packaging on Windows.
            mode = 0o755 if name == executable else 0o644
            info.external_attr = (stat.S_IFREG | mode) << 16
            package.writestr(info, path.read_bytes(), compress_type=ZIP_DEFLATED)

    with ZipFile(archive) as package:
        if package.namelist() != list(files):
            raise SystemExit(f"Unexpected files in {archive}")
        for name, path in files.items():
            if package.read(name) != path.read_bytes():
                raise SystemExit(f"Invalid archive entry: {name}")
        if executable:
            info = package.getinfo(executable)
            if info.create_system != 3 or stat.S_IMODE(info.external_attr >> 16) != 0o755:
                raise SystemExit(f"Missing executable permissions: {executable}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rid", choices=["linux-x64", "win-x64"])
    parser.add_argument("--publish-dir", type=Path, help="Clean self-contained extractor publish directory")
    args = parser.parse_args()
    if bool(args.rid) != bool(args.publish_dir):
        parser.error("--rid and --publish-dir must be provided together")

    dll = ROOT / "bin" / "Release" / "net8.0" / f"{PLUGIN}.dll"
    if not dll.is_file() or not dll.stat().st_size:
        raise SystemExit(f"Build the Release plugin first: {dll}")

    files = {f"{PLUGIN}/{dll.name}": dll}
    output = ROOT / "artifacts"
    output.mkdir(exist_ok=True)
    archive = output / f"{PLUGIN}.zip"
    executable = None
    if args.rid:
        files.update(extractor_files(args.publish_dir, args.rid))
        archive = output / f"{PLUGIN}-Clip-{args.rid}.zip"
        if args.rid == "linux-x64":
            executable = f"{PLUGIN}/clip-extractor/{EXTRACTOR}"

    with NamedTemporaryFile(dir=output, delete=False) as temp:
        staged = Path(temp.name)
    try:
        write_and_verify(staged, files, executable)
        staged.replace(archive)
    finally:
        staged.unlink(missing_ok=True)
    print(f"Verified {archive.name} ({len(files)} files)")


if __name__ == "__main__":
    main()
