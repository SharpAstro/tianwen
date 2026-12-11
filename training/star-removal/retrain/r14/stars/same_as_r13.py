"""Whether an export of one session matches a reference export of it byte for byte (R13's own, or main's build's): every tile
file of the session's folder, and the session's rows of tiles-manifest.jsonl, degradations.jsonl and injections.jsonl (the
reference's files read, never written). The second argument is the reference, which the printout calls "R13's"."""
import hashlib
import os
import sys

mine, r13, session = sys.argv[1], sys.argv[2], sys.argv[3]


def digest(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


slug_dirs = os.listdir(os.path.join(mine, "tiles"))
assert len(slug_dirs) == 1, slug_dirs
slug = slug_dirs[0]
a, b = os.path.join(mine, "tiles", slug), os.path.join(r13, "tiles", slug)
files = sorted(os.listdir(a))
other = sorted(os.listdir(b))
same = sum(1 for f in files if f in other and digest(os.path.join(a, f)) == digest(os.path.join(b, f)))
print(f"tiles: {len(files)} mine, {len(other)} R13's, {same} byte-identical")
key = f'"SessionId":"{session}"'
for name in ("tiles-manifest.jsonl", "degradations.jsonl", "injections.jsonl"):
    with open(os.path.join(mine, name), encoding="utf-8") as f:
        rows_mine = [l.rstrip("\n") for l in f if key in l]
    rows_r13 = []
    with open(os.path.join(r13, name), encoding="utf-8") as f:
        for l in f:
            if key in l:
                rows_r13.append(l.rstrip("\n"))
    print(f"{name}: {len(rows_mine)} mine, {len(rows_r13)} R13's, identical {rows_mine == rows_r13}")
