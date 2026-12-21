"""Exercise the service in a disposable workspace with throwaway packages and keys."""
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import threading
from urllib.request import Request, urlopen

ROOT = Path(__file__).resolve().parents[1]


def test_service(tmp):
    for folder in ["server", "tools"]:
        (tmp / folder).mkdir()
        for f in (ROOT / folder).glob("*.py"):
            shutil.copy2(f, tmp / folder)

    def run(*args):
        subprocess.run([sys.executable, *args], cwd=tmp, check=True)

    project = tmp / "Example"
    (project / "Assets").mkdir(parents=True)
    (project / "ProjectSettings").mkdir()
    run("tools/init_project.py", str(project))
    identity = (project / "Assets/Resources/ProjectUpdateSettings.json").read_bytes()
    run("tools/init_project.py", str(project))
    assert (project / "Assets/Resources/ProjectUpdateSettings.json").read_bytes() == identity
    sys.path.insert(0, str(tmp / "server"))
    import server
    app = server.Server(("127.0.0.1", 0), server.Handler)
    base = f"http://127.0.0.1:{app.server_port}"
    threading.Thread(target=app.serve_forever, daemon=True).start()

    def request(path, body=None, headers=None):
        data = None if body is None else json.dumps(body).encode()
        req = Request(base + path, data, headers or {"Content-Type": "application/json"})
        with urlopen(req, timeout=15) as res:
            return res.status, res.read()

    try:
        assert request("/api/manifest")[0] == 204
        assert b'id="notesTitle"' in request("/admin")[1]
        (tmp / "player").mkdir()
        (tmp / "player/Example.exe").write_bytes(b"fixture")
        for version in ["1.0.0", "1.0.1"]:
            (tmp / "player/test.assets").write_bytes(b"A" * 600000 + version.encode())
            run("tools/publish.py", "player", version, "--set-latest")
        run("tools/inspect_incremental.py", "1.0.0", "1.0.1")
        request("/admin/api/notes", dict(version="1.0.1", title="Test", notes="Fixture notes"))
        manifest = json.loads(request("/api/manifest?current=1.0.0")[1])
        assert manifest["version"] == "1.0.1" and manifest["sig"] and manifest["notes"]["title"] == "Test"
        assert request("/api/manifest?current=1.0.1")[0] == 204
        assert request("/files/1.0.1/Example.exe", headers={"Range": "bytes=1-3"}) == (206, b"ixt")
        request("/admin/api/set-current", dict(version="1.0.0"))
        assert json.loads(request("/api/config")[1])["currentVersion"] == "1.0.0"
    finally:
        app.shutdown()
        app.server_close()


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as tmp:
        test_service(Path(tmp))
    print("PASS")
