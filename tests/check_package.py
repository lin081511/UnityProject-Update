"""Compare the Unity export with the source tree without unpacking it to disk."""
import tarfile
from pathlib import Path

root = Path(__file__).resolve().parents[1]
source = root / 'UnityPackage'
expected = {f.relative_to(source).as_posix() for f in source.rglob('*') if f.suffix in ('.cs', '.asmdef')}
seen = set()
with tarfile.open(root / "dist/ProjectUpdate.unitypackage") as archive:
    for entry in archive:
        if not entry.name.endswith('/pathname'):
            continue
        name = archive.extractfile(entry).read().decode('utf-8')
        if name in ('Assets/ProjectUpdate','Assets/ProjectUpdate/Editor','Assets/ProjectUpdate/Runtime'):
            continue
        assert name.startswith('Assets/ProjectUpdate/')
        path = name[len('Assets/ProjectUpdate/'):]
        assert path in expected and path not in seen, name
        prefix = entry.name.rsplit('/', 1)[0]
        content = archive.extractfile(prefix + '/asset').read()
        assert content.replace(b'\r\n', b'\n') == (source / path).read_bytes().replace(b'\r\n', b'\n'), name
        assert prefix.split('/')[-1] in (source / (path + '.meta')).read_text(), name
        seen.add(path)
assert expected == seen, expected - seen
print(f'PASS {len(seen)} Unity files and GUIDs')
