"""R18's proof (chain.ps1 step 1b): Running Chicken 2026-02-20 exported alone by R18's frozen binary with R16's exact recipe,
against R16's own export of it (<rounds>/r16/test/export-1): every file of its tiles folder byte for byte
(sha256) and its rows of tiles-manifest.jsonl, injections.jsonl and degradations.jsonl line for line. Identical means nothing
merged since R16's binary moved a draw except through options R18 turns on.
    python -I proof_compare.py <new export folder>     exit 0 identical, 1 not
"""
import hashlib
import os
import sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path

R16 = machine_path("rounds") + "/r16/test/export-1"
RC = "QHYCCD-QHY294C_IDAS-LPS-D3_Running-Chicken-Nebula_2026-02-20_QHY294PROC_Running Chicken Nebula_IDAS LPS D3"
FILES = ("tiles-manifest.jsonl", "injections.jsonl", "degradations.jsonl")


def sha(p):
    h = hashlib.sha256()
    with open(p, "rb") as f:
        for b in iter(lambda: f.read(1 << 22), b""):
            h.update(b)
    return h.hexdigest()


def tree(root):
    d = f"{root}/tiles/{RC}"
    return {n: sha(f"{d}/{n}") for n in sorted(os.listdir(d))}


def rows(root, name):
    key = f'"Tile":"tiles/{RC}/'
    return [ln.rstrip("\n") for ln in open(f"{root}/{name}", encoding="utf-8") if key in ln]


def main(new):
    a, b = tree(R16), tree(new)
    print(f"files: {len(b)} against R16's {len(a)}")
    ok = True
    if set(a) != set(b):
        ok = False
        print(f"FILE SETS DIFFER: only in R16 {sorted(set(a) - set(b))[:5]}, only in the new {sorted(set(b) - set(a))[:5]}")
    diff = [n for n in a if n in b and a[n] != b[n]]
    if diff:
        ok = False
    print(f"files whose bytes differ: {len(diff)} {diff[:8]}")
    for f in FILES:
        ra, rb = rows(R16, f), rows(new, f)
        same = ra == rb
        ok = ok and same
        print(f"{f}: {len(rb)} rows against {len(ra)}; in order {same}")
    print("IDENTICAL" if ok else "NOT IDENTICAL")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1]))
