"""Bind one isolated update service to a Unity project. Never copy a private key to Unity."""
import argparse
import json
import subprocess
import sys
from pathlib import Path
from urllib.parse import urlsplit

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "server"))
import server


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("project", type=Path, help="Unity project root")
    parser.add_argument("--url", help="Client-facing URL, defaults to loopback")
    parser.add_argument("--port", type=int)
    args = parser.parse_args()
    project = args.project.resolve()
    if not (project / "Assets").is_dir() or not (project / "ProjectSettings").is_dir():
        parser.error("Expected a Unity project with Assets and ProjectSettings")
    if ROOT.is_relative_to(project / "Assets") or ROOT.is_relative_to(project / "Packages"):
        parser.error("Keep the service outside Unity Assets and Packages")
    cfg = server.load_config()
    port = args.port if args.port is not None else cfg["port"]
    if not 1 <= port <= 65535:
        parser.error("Invalid port")
    asset = project / "Assets/Resources/ProjectUpdateSettings.json"
    local = project / "UserSettings/ProjectUpdate.local.txt"
    settings = json.loads(asset.read_text(encoding="utf-8-sig")) if asset.exists() else {}
    url = args.url or settings.get("serverUrl") or f"http://127.0.0.1:{port}"
    if args.port and not args.url and url == f"http://127.0.0.1:{cfg['port']}":
        url = f"http://127.0.0.1:{port}"
    parsed = urlsplit(url)
    if parsed.scheme not in ("http", "https") or not parsed.hostname or parsed.username or parsed.query or parsed.fragment:
        parser.error("Use an http(s) URL without credentials, query or fragment")
    openssl = server._resolve_openssl()
    key = Path(server.SIGN_KEY_PATH)
    key.parent.mkdir(mode=0o700, exist_ok=True)
    if not key.exists():
        if settings.get("modulus") or server.available_versions():
            parser.error("Restore the original signing key before continuing")
        with key.open("xb") as f:
            key.chmod(0o600)
            subprocess.run([openssl, "genrsa", "2048"], stdout=f, check=True)
    output = subprocess.check_output([openssl, "rsa", "-in", str(key), "-noout", "-modulus"], text=True)
    modulus = output.strip().split("=", 1)[1]
    if len(modulus) != 512 or settings.get("modulus", modulus) != modulus:
        parser.error("Existing project identity does not match this service")
    settings.setdefault("maxConcurrency", 4)
    settings.setdefault("timeoutSeconds", 10)
    settings.update(serverUrl=url.rstrip("/"), modulus=modulus)
    asset.parent.mkdir(parents=True, exist_ok=True)
    local.parent.mkdir(parents=True, exist_ok=True)
    asset.write_text(json.dumps(settings, indent=2) + "\n", encoding="utf-8")
    local.write_text(str(ROOT), encoding="utf-8")
    server.save_config({"port": port})
    print(f"Client: {url}\nAdmin: http://127.0.0.1:{port}/admin\nSettings: {asset}")


if __name__ == "__main__":
    main()
