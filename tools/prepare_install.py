"""Create a clean, standalone first install, including the Windows updater."""
import argparse
import shutil
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("version", help="Previously published package")
    cli.add_argument("destination", type=Path, help="New directory outside the service")
    args = cli.parse_args()
    import re
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", args.version):
        cli.error("Expected a three-part version")
    src = ROOT / "server/packages" / args.version
    dst = args.destination.resolve()
    if not src.is_dir() or dst.exists() or dst.is_relative_to(ROOT / "server"):
        cli.error("Select an existing version and a new destination outside server/")
    updater = ROOT / "build/updater"
    subprocess.run(["dotnet", "publish", str(ROOT / "updater-src/Updater.csproj"),
                    "-c", "Release", "-o", str(updater)], check=True)
    if not (updater / "updater.exe").is_file():
        cli.error("Updater build did not produce updater.exe")
    shutil.copytree(src, dst)
    (dst / "updater").mkdir()
    shutil.copy2(updater / "updater.exe", dst / "updater/updater.exe")
    print(f"First install ready: {dst}")


if __name__ == "__main__":
    main()
