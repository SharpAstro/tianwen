"""R22: proves R22's teacher cache is R18's (<rounds>/r18/cache-teach) less omega Cen 2026-02-20's cells, to the
byte (the cell keys; per cell its tiles, noise planes and which slots have one, catalogue planes, star targets; empty-window
targets reported), and, given a mask, that R22's mask (R18's frozen verb on R22's cache) equals R18's mask cell for cell.
    python -I verify_teach.py <cache> [<mask.keep.u8>]
"""
import json, sys
import numpy as np
import os
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path

R18C = machine_path("rounds") + "/r18/cache-teach"
R18M = machine_path("rounds") + "/r18/teach.keep.u8"
OMEGA = "QHYCCD-QHY294C/IDAS-LPS-D3/Omega-Cen-Cluster/2026-02-20|QHY294PROC|ome Cen Cluster|IDAS LPS D3"
TILE = 256

cache = sys.argv[1]
mask = sys.argv[2] if len(sys.argv) > 2 else None
mt = json.load(open(f"{R18C}/meta.json", encoding="utf-8"))
mn = json.load(open(f"{cache}/meta.json", encoding="utf-8"))
for k in ("slots", "injected", "has_subs", "draws", "channels", "catalogue_version", "mono_as_rgb_sessions", "val_cells"):
    if mt.get(k) != mn.get(k):
        raise SystemExit(f"meta {k}: R18 {mt.get(k)!r}, new {mn.get(k)!r}")
old = [tuple(k) for k in mt["keys"]]
new = [tuple(k) for k in mn["keys"]]
want = [k for k in old if k[0] != OMEGA]
if sorted(new) != sorted(want):
    raise SystemExit(f"keys differ: {len(new)} in the cache, {len(want)} wanted; extra {sorted(set(new) - set(want))[:3]}, "
                     f"lacking {sorted(set(want) - set(new))[:3]}")
idx = {k: i for i, k in enumerate(old)}
S, C, D = mt["slots"], mt["channels"], mt["draws"]
no, nn = len(old), len(new)


def mm(path, n, shape):
    return np.memmap(path, dtype=np.float16, mode="r", shape=(n,) + shape)


for what, f, shape in (("tiles", "tiles.f16", (S, C, TILE, TILE)), ("noise planes", "sigma.f16", (S, TILE, TILE)),
                       ("catalogue", "catalogue.f16", (D, 4, TILE, TILE))):
    a, b = mm(f"{R18C}/{f}", no, shape), mm(f"{cache}/{f}", nn, shape)
    bad = [new[j] for j in range(nn) if not np.array_equal(a[idx[new[j]]].view(np.uint16), b[j].view(np.uint16))]
    if bad:
        raise SystemExit(f"{what}: {len(bad)} of {nn} cells differ from R18's, e.g. {bad[:2]}")
    print(f"{what}: all {nn} cells equal R18's to the byte")
for what, f in (("noise-plane slots", "sigma_has.npy"), ("star targets", "stars.npy")):
    a, b = np.load(f"{R18C}/{f}"), np.load(f"{cache}/{f}")
    bad = [new[j] for j in range(nn) if not np.array_equal(a[idx[new[j]]], b[j])]
    if bad:
        raise SystemExit(f"{what}: {len(bad)} of {nn} cells differ from R18's, e.g. {bad[:2]}")
    print(f"{what}: all {nn} cells equal R18's")
a, b = np.load(f"{R18C}/empty.npy"), np.load(f"{cache}/empty.npy")
print(f"empty-window targets: {sum(1 for j in range(nn) if np.array_equal(a[idx[new[j]]], b[j]))} of {nn} cells equal R18's (reported)")
if mask:
    a = np.fromfile(R18M, dtype=np.uint8).reshape(no, D, TILE, TILE)
    b = np.fromfile(mask, dtype=np.uint8).reshape(nn, D, TILE, TILE)
    bad = [new[j] for j in range(nn) if not np.array_equal(a[idx[new[j]]], b[j])]
    if bad:
        raise SystemExit(f"mask: {len(bad)} of {nn} cells differ from R18's mask, e.g. {bad[:2]}")
    print(f"mask: all {nn} cells equal R18's mask to the byte ({int((b == 0).sum())} px left out)")
print(f"verified: {nn} cells, R18's {no} less {no - nn} (omega Cen's)")
